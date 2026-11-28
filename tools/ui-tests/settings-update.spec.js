const { test, expect } = require('@playwright/test');

// A waiting update shows in the settings page's header, seen from every section: the Updates card is far down
// General, so an update used to go unnoticed. The button runs the same update as the card's "Update now".
async function open(page, status, installed = true) {
  await page.goto('/settings/#shortcuts');
  await expect(page.locator('#save')).toBeVisible();
  await page.evaluate(([st, installed]) => {
    const original = window.fetch;
    window.applied = 0;
    window.updateStatus = st;
    window.fetch = (url, options) => {
      const path = String(url);
      if (path === '/api/update') return Promise.resolve(Response.json({ status: window.updateStatus, auto: true, installed }));
      if (path === '/api/update/apply') { window.applied++; return Promise.resolve(Response.json({ ok: true })); }
      return original(url, options);
    };
    return loadInfo();
  }, [status, installed]);
  return page.locator('#updTop');
}
const status = (over) => ({ agentVersion: '0.9.22', appVersion: '0.9.22', latest: '0.9.23', agentUpdate: false, appUpdate: false,
  lastCheck: Date.now(), state: 'idle', error: null, ...over });

test('no update, no button in the header', async ({ page }) => {
  const top = await open(page, status({ latest: '0.9.22' }));
  await expect(top).toBeHidden();
});

test('an update shows in the header on every section, and the button installs it', async ({ page }) => {
  const top = await open(page, status({ agentUpdate: true, appUpdate: true }));
  await expect(top).toBeVisible();
  await expect(top).toHaveText('Update to 0.9.23');
  await expect(top).toHaveAttribute('title', /0\.9\.22 → 0\.9\.23/);
  await page.goto('/settings/#webhooks'); // same document: the header stays
  await expect(top).toBeVisible();
  await top.click();
  await expect.poll(() => page.evaluate(() => window.applied)).toBe(1);
});

test('the header button waits for unsaved changes, since the agent restarts', async ({ page }) => {
  const top = await open(page, status({ agentUpdate: true }));
  await page.goto('/settings/#general');
  const theme = page.locator('[data-bind="display.theme"]');
  await theme.selectOption((await theme.inputValue()) === 'graphite' ? 'warm' : 'graphite');
  await expect(page.locator('#save')).toBeEnabled();
  await top.click();
  await expect(page.locator('#toast')).toContainText('Save your changes first');
  expect(await page.evaluate(() => window.applied)).toBe(0);
});

test('while the update runs the button says so and cannot be pressed again', async ({ page }) => {
  const top = await open(page, status({ agentUpdate: true, state: 'updating agent' }));
  await expect(top).toHaveText('Updating…');
  await expect(top).toBeDisabled();
});

test('a copy outside the installed folder gets no update button for itself, only for the phone app', async ({ page }) => {
  // it never updates itself (#497): a button would do nothing; the Updates card says why instead
  const top = await open(page, status({ agentUpdate: true }), false);
  await expect(top).toBeHidden();
  await expect(page.locator('#updApply')).toBeHidden();
  await expect(page.locator('#updInfo')).toContainText('not the installed copy');
  await page.evaluate(() => { window.updateStatus = { ...window.updateStatus, appUpdate: true }; return loadInfo(); });
  await expect(top).toBeVisible();
  await expect(top).not.toHaveAttribute('title', /Agent:/);
});

test('an update that could not install says why, on whichever section the button was pressed', async ({ page }) => {
  const top = await open(page, status({ appUpdate: true }));
  await page.evaluate(() => { window.updateStatus.error = 'The phone app was not updated.'; });
  await top.click();
  await expect(page.locator('#toast')).toContainText('The phone app was not updated.', { timeout: 10_000 });
});

test('a retry that is still running does not show the earlier failure', async ({ page }) => {
  // apply answers before the install is done, and the agent keeps the old error until the retry succeeds
  const top = await open(page, status({ appUpdate: true, error: 'The earlier failure.' }));
  await page.evaluate(() => {
    const original = window.fetch;
    window.polls = 0;
    window.toasts = [];
    new MutationObserver(() => window.toasts.push(document.getElementById('toast').textContent))
      .observe(document.getElementById('toast'), { childList: true, characterData: true, subtree: true });
    window.fetch = (url, options) => {
      if (String(url) === '/api/update') {
        const done = ++window.polls > 5;
        window.updateStatus = { ...window.updateStatus, state: done ? 'idle' : 'installing the phone app', error: done ? null : 'The earlier failure.' };
      }
      return original(url, options);
    };
  });
  await top.click();
  // the first answer after the run is over, and the page's refresh behind it
  await expect.poll(() => page.evaluate(() => window.polls), { timeout: 20_000 }).toBeGreaterThan(6);
  expect(await page.evaluate(() => window.toasts)).not.toContain('The earlier failure.');
  await expect(top).toBeEnabled();
});

test('a run longer than a minute still ends with its error', async ({ page }) => {
  // the APK download alone may take up to five minutes; a fixed number of polls would give up before it is done
  await page.clock.install();
  const top = await open(page, status({ appUpdate: true }));
  await page.evaluate(() => {
    const original = window.fetch;
    window.polls = 0;
    window.fetch = (url, options) => {
      if (String(url) === '/api/update') {
        const done = ++window.polls > 90;
        window.updateStatus = { ...window.updateStatus, state: done ? 'idle' : 'updating phone app', error: done ? 'The late failure.' : null };
      }
      return original(url, options);
    };
  });
  await top.click();
  await page.clock.runFor(100_000);
  await expect(page.locator('#toast')).toContainText('The late failure.');
});
