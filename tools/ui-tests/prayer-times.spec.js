// Offline Prayer times widget: astronomical accuracy across cities/dates (including high latitudes & polar day),
// Diyanet offsets, countdown across midnight, location label & validation, Sunrise toggle and 12h/24h formatting.
const { test, expect } = require('@playwright/test');

async function showPage(page, widgets, { display = {}, weather } = {}) {
  await page.goto('/panel/');
  await page.evaluate(({ widgets, display, weather }) => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    const next = {
      ...cfg,
      display: { ...(cfg.display || {}), ...display },
      pages: [{ id: 'test', title: 'Test', icon: '', enabled: true, widgets }],
      shortcuts: cfg.shortcuts || [],
    };
    if (weather !== undefined) next.weather = weather;
    localStorage.setItem('pb-demo-config', JSON.stringify(next));
  }, { widgets, display, weather });
  await page.reload();
}

test('computed prayer times match published tables for Cairo, Mecca, New York, Istanbul (Diyanet) and high-latitude Oslo', async ({ page }) => {
  await page.goto('/panel/');
  const results = await page.evaluate(async () => {
    const { computePrayerTimes, PRAYER_METHODS } = await import('./widgets/prayer-times.js');
    const mins = (d) => d.getHours() * 60 + d.getMinutes();
    const pack = (t) => ({
      fajr: mins(t.fajr),
      sunrise: mins(t.sunrise),
      dhuhr: mins(t.dhuhr),
      asr: mins(t.asr),
      maghrib: mins(t.maghrib),
      isha: mins(t.isha),
      estimated: t.estimated,
    });

    // Cairo, Egypt — 2026-03-21 (equinox), UTC+2, Egyptian General Authority (19.5° / 17.5°)
    const cairo = pack(computePrayerTimes(new Date(2026, 2, 21, 12, 0, 0), 30.0444, 31.2357, {
      method: 'egypt', asr: 'standard', tzHours: 2,
    }));

    // Mecca, Saudi Arabia — 2026-06-21 (non-Ramadan), UTC+3, Umm al-Qura (18.5° / +90 min)
    const mecca = pack(computePrayerTimes(new Date(2026, 5, 21, 12, 0, 0), 21.4225, 39.8262, {
      method: 'makkah', asr: 'standard', tzHours: 3,
    }));

    // Mecca, Saudi Arabia — 2027-02-15 (8 Ramadan 1448), UTC+3, Umm al-Qura (+120 min in Ramadan)
    const meccaRamadan = pack(computePrayerTimes(new Date(2027, 1, 15, 12, 0, 0), 21.4225, 39.8262, {
      method: 'makkah', asr: 'standard', tzHours: 3,
    }));

    // New York, USA — 2026-01-15 (winter), UTC-5, ISNA (15° / 15°), Standard vs Hanafi Asr
    const nyStd = pack(computePrayerTimes(new Date(2026, 0, 15, 12, 0, 0), 40.7128, -74.0060, {
      method: 'isna', asr: 'standard', tzHours: -5,
    }));
    const nyHanafi = pack(computePrayerTimes(new Date(2026, 0, 15, 12, 0, 0), 40.7128, -74.0060, {
      method: 'isna', asr: 'hanafi', tzHours: -5,
    }));

    // Istanbul, Turkey — 2026-03-21, UTC+3: Diyanet applies fixed offsets vs MWL (-7 sunrise, +5 dhuhr, +4 asr, +7 maghrib)
    const istMwl = pack(computePrayerTimes(new Date(2026, 2, 21, 12, 0, 0), 41.0082, 28.9784, {
      method: 'mwl', asr: 'standard', tzHours: 3,
    }));
    const istDiyanet = pack(computePrayerTimes(new Date(2026, 2, 21, 12, 0, 0), 41.0082, 28.9784, {
      method: 'diyanet', asr: 'standard', tzHours: 3,
    }));

    // Oslo, Norway — 2026-06-21 (high latitude summer, sun never dips 18° below horizon), UTC+2, MWL
    const osloAngle = pack(computePrayerTimes(new Date(2026, 5, 21, 12, 0, 0), 59.9139, 10.7522, {
      method: 'mwl', asr: 'standard', highLat: 'angle', tzHours: 2,
    }));
    const osloMid = pack(computePrayerTimes(new Date(2026, 5, 21, 12, 0, 0), 59.9139, 10.7522, {
      method: 'mwl', asr: 'standard', highLat: 'midnight', tzHours: 2,
    }));

    // Tromsø, Norway — 2026-06-21 (polar midnight sun), must never produce NaN and must flag estimated
    const tromso = computePrayerTimes(new Date(2026, 5, 21, 12, 0, 0), 69.6492, 18.9553, {
      method: 'mwl', highLat: 'angle', tzHours: 2,
    });
    const tromsoFinite = ['fajr', 'sunrise', 'dhuhr', 'asr', 'maghrib', 'isha'].every((k) => Number.isFinite(tromso[k].getTime()));

    return {
      methods: Object.keys(PRAYER_METHODS),
      diyanetName: PRAYER_METHODS.diyanet.name,
      cairo,
      mecca,
      meccaRamadan,
      nyStd,
      nyHanafi,
      istMwl,
      istDiyanet,
      osloAngle,
      osloMid,
      tromsoFinite,
      tromsoEstimated: tromso.estimated,
    };
  });

  expect(results.diyanetName).toBe('Diyanet');
  expect(results.methods).toEqual(expect.arrayContaining(['mwl', 'isna', 'egypt', 'makkah', 'diyanet', 'karachi']));

  // Helper: within ±2 minutes of published reference time (handles wrap-around past midnight)
  const near = (actual, h, m) => {
    const diff = Math.abs(actual - (h * 60 + m));
    expect(Math.min(diff, 1440 - diff)).toBeLessThanOrEqual(2);
  };

  // Published Cairo 2026-03-21 (Egypt 19.5/17.5): Fajr 04:31, Sunrise 05:58, Dhuhr 12:02, Asr 15:30, Maghrib 18:07, Isha 19:24
  near(results.cairo.fajr, 4, 31);
  near(results.cairo.sunrise, 5, 58);
  near(results.cairo.dhuhr, 12, 2);
  near(results.cairo.asr, 15, 30);
  near(results.cairo.maghrib, 18, 7);
  near(results.cairo.isha, 19, 24);
  expect(results.cairo.estimated).toBe(false);

  // Published Mecca 2026-06-21 (Umm al-Qura 18.5 / +90m): Fajr 04:11, Sunrise 05:39, Dhuhr 12:22, Asr 15:42, Maghrib 19:06, Isha 20:36
  near(results.mecca.fajr, 4, 11);
  near(results.mecca.sunrise, 5, 39);
  near(results.mecca.dhuhr, 12, 22);
  near(results.mecca.asr, 15, 42);
  near(results.mecca.maghrib, 19, 6);
  expect(results.mecca.isha - results.mecca.maghrib).toBe(90);

  // Published Mecca 2027-02-15 (8 Ramadan 1448, Umm al-Qura +120m): Maghrib 18:18, Isha 20:18
  near(results.meccaRamadan.maghrib, 18, 18);
  near(results.meccaRamadan.isha, 20, 18);
  expect(results.meccaRamadan.isha - results.meccaRamadan.maghrib).toBe(120);

  // Published New York 2026-01-15 (ISNA 15/15): Fajr 05:57, Sunrise 07:19, Dhuhr 12:05, Asr 14:32 (Hanafi ~15:09), Maghrib 16:52, Isha 18:14
  near(results.nyStd.fajr, 5, 57);
  near(results.nyStd.sunrise, 7, 19);
  near(results.nyStd.dhuhr, 12, 5);
  near(results.nyStd.asr, 14, 32);
  near(results.nyStd.maghrib, 16, 52);
  near(results.nyStd.isha, 18, 14);
  expect(results.nyHanafi.asr).toBeGreaterThan(results.nyStd.asr + 25);

  // Diyanet fixed offsets relative to MWL (Sunrise -7, Dhuhr +5, Asr +4, Maghrib +7)
  expect(results.istDiyanet.sunrise - results.istMwl.sunrise).toBe(-7);
  expect(results.istDiyanet.dhuhr - results.istMwl.dhuhr).toBe(5);
  expect(results.istDiyanet.asr - results.istMwl.asr).toBe(4);
  expect(results.istDiyanet.maghrib - results.istMwl.maghrib).toBe(7);

  // Oslo 2026-06-21 (MWL angle-based): Fajr ~02:21, Sunrise ~03:54, Dhuhr ~13:19, Maghrib ~22:43, Isha ~00:12
  near(results.osloAngle.fajr, 2, 21);
  near(results.osloAngle.sunrise, 3, 54);
  near(results.osloAngle.dhuhr, 13, 19);
  near(results.osloAngle.maghrib, 22, 43);
  near(results.osloAngle.isha, 0, 12);
  expect(results.osloAngle.estimated).toBe(false);

  // Middle-of-the-night places Fajr at half the night before sunrise (~01:18)
  near(results.osloMid.fajr, 1, 18);
  expect(results.osloMid.fajr).toBeLessThan(results.osloAngle.fajr);
  expect(results.tromsoFinite).toBe(true);
  expect(results.tromsoEstimated).toBe(true);
});

test('countdown crosses midnight to tomorrow Fajr and location validation distinguishes missing vs invalid', async ({ page }) => {
  await page.goto('/panel/');
  const out = await page.evaluate(async () => {
    const { nextPrayer, formatCountdown, resolveLocation } = await import('./widgets/prayer-times.js');
    // 23:30:00 in Cairo (after Isha) -> must target tomorrow's Fajr
    const late = new Date(2026, 2, 21, 23, 30, 0);
    const np = nextPrayer(late, 30.0444, 31.2357, { method: 'egypt', tzHours: 2 });
    const diffMs = np.time.getTime() - late.getTime();
    // 00:05 in Oslo summer -> previous day's post-midnight Isha (~00:12) must be selected before today's Fajr
    const osloAfterMidnight = new Date(2026, 5, 22, 0, 5, 0);
    const osloNext = nextPrayer(osloAfterMidnight, 59.9139, 10.7522, { method: 'mwl', highLat: 'angle', tzHours: 2 });
    // Extreme longitude/timezone mismatch (e.g. lon=180 while panel is UTC-10): must still return a strictly future prayer
    const honoluluLate = new Date(2026, 5, 22, 23, 30, 0);
    const farNext = nextPrayer(honoluluLate, 21.3069, 180, { method: 'mwl', tzHours: -10 });
    return {
      key: np.key,
      tomorrow: np.tomorrow,
      nextDay: np.time.getDate(),
      countdown: formatCountdown(diffMs),
      diffHours: diffMs / 3600000,
      osloNextKey: osloNext.key,
      osloNextTomorrow: osloNext.tomorrow,
      farNextAfterNow: farNext.time.getTime() > honoluluLate.getTime(),
      locWeather: resolveLocation({}, { city: 'Cairo', lat: 30.0444, lon: 31.2357 }),
      locOverride: resolveLocation({ lat: '21.4225', lon: '39.8262' }, { city: 'Cairo', lat: 30.0444, lon: 31.2357 }),
      locZero: resolveLocation({ lat: '0', lon: '0' }, {}),
      locWhitespace: resolveLocation({ lat: '30', lon: '   ' }, { lat: 30.0444, lon: 31.2357 }),
      locOutOfRange: resolveLocation({ lat: '95', lon: '10' }, { lat: 30.0444, lon: 31.2357 }),
      locPartial: resolveLocation({ lat: '30', lon: '' }, { lat: 30.0444, lon: 31.2357 }),
      locMissing: resolveLocation({}, {}),
    };
  });

  expect(out.key).toBe('fajr');
  expect(out.tomorrow).toBe(true);
  expect(out.nextDay).toBe(22);
  expect(out.diffHours).toBeGreaterThan(4.5);
  expect(out.diffHours).toBeLessThan(5.5);
  expect(out.countdown).toMatch(/^0[45]:\d{2}:\d{2}$/);
  expect(out.osloNextKey).toBe('isha');
  expect(out.osloNextTomorrow).toBe(false);
  expect(out.farNextAfterNow).toBe(true);
  expect(out.locWeather).toEqual({ coords: { lat: 30.0444, lon: 31.2357 }, label: 'Cairo', invalid: false });
  expect(out.locOverride).toEqual({ coords: { lat: 21.4225, lon: 39.8262 }, label: '21.42, 39.83', invalid: false });
  expect(out.locZero).toEqual({ coords: { lat: 0, lon: 0 }, label: '0.00, 0.00', invalid: false });
  expect(out.locWhitespace).toEqual({ coords: null, label: '', invalid: true });
  expect(out.locOutOfRange).toEqual({ coords: null, label: '', invalid: true });
  expect(out.locPartial).toEqual({ coords: null, label: '', invalid: true });
  expect(out.locMissing).toEqual({ coords: null, label: '', invalid: false });
});

test('widget renders schedule, location label, optional Sunrise, 12h format, missing/invalid notices and polar estimate', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (e) => errors.push(String(e)));

  // Default 5 rows (no Sunrise), 24h format, shows city in title bar
  await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: { method: 'egypt' } }], {
    display: { hour12: false },
    weather: { city: 'Cairo', lat: 30.0444, lon: 31.2357 },
  });
  const w = page.locator('.w-prayer-times');
  await expect(w.locator('.w-title .w-sub')).toHaveText('Cairo');
  await expect(w.locator('.pt-row')).toHaveCount(5);
  await expect(w.locator('.pt-cd')).toHaveText(/^\d{2}:\d{2}:\d{2}$/);
  await expect(w.locator('.pt-note')).toBeHidden();
  await expect(w.locator('.pt-est')).toBeHidden();

  // With Sunrise enabled + 12h format + coordinate override shows formatted coords
  await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: { method: 'egypt', sunrise: true, lat: '21.4225', lon: '39.8262' } }], {
    display: { hour12: true },
    weather: { city: 'Cairo', lat: 30.0444, lon: 31.2357 },
  });
  await expect(w.locator('.w-title .w-sub')).toHaveText('21.42, 39.83');
  await expect(w.locator('.pt-row')).toHaveCount(6);
  await expect(w.locator('.pt-v').first()).toHaveText(/\b(?:AM|PM)\b/i);

  // Missing location shows missing-location notice
  await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: {} }], {
    weather: { city: '', lat: null, lon: null },
  });
  await expect(w.locator('.pt-note')).toBeVisible();
  await expect(w.locator('.pt-note')).toHaveText('Set a location in Weather or widget options');
  await expect(w.locator('.pt-list')).toBeHidden();

  // Invalid override shows invalid-coordinates notice (not missing-location)
  await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: { lat: '95', lon: '10' } }], {
    weather: { city: 'Cairo', lat: 30.0444, lon: 31.2357 },
  });
  await expect(w.locator('.pt-note')).toBeVisible();
  await expect(w.locator('.pt-note')).toHaveText('Invalid coordinates in Weather or widget options');
  expect(errors).toEqual([]);
});

test.describe('after Isha and polar day', () => {
  test.use({ timezoneId: 'Africa/Cairo' });

  test('after Isha today Fajr is not highlighted, and polar day marks times as estimated', async ({ page }) => {
    await page.addInitScript(() => {
      // Pin to 2026-06-21 23:30 local time (after Isha in Cairo, and polar midnight sun in Tromsø)
      const FIXED = new Date(2026, 5, 21, 23, 30, 0).getTime();
      const RealDate = Date;
      window.Date = class extends RealDate {
        constructor(...args) { super(...(args.length ? args : [FIXED])); }
        static now() { return FIXED; }
      };
    });

    await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: { method: 'egypt' } }], {
      display: { hour12: false },
      weather: { city: 'Cairo', lat: 30.0444, lon: 31.2357 },
    });
    const w = page.locator('.w-prayer-times');
    await expect(w.locator('.pt-next-name')).toHaveText('Fajr');
    await expect(w.locator('.pt-row.now')).toHaveCount(0);

    // Tromsø in June: estimated notice visible and times prefixed with ~
    await showPage(page, [{ id: 'p', type: 'prayer-times', x: 0, y: 0, w: 4, h: 3, options: { method: 'mwl' } }], {
      display: { hour12: false },
      weather: { city: 'Tromsø', lat: 69.6492, lon: 18.9553 },
    });
    await expect(w.locator('.pt-est')).toBeVisible();
    await expect(w.locator('.pt-est')).toHaveText('Estimated (polar day/night)');
    await expect(w.locator('.pt-v').first()).toHaveText(/^~/);
  });
});
