const { test, expect } = require('@playwright/test');

// A row of the GitHub widget opens its pull request on the phone through the Android app, which builds the address
// itself from the repository and number. Without the app (a panel in a browser) the rows stay plain text.
const PAGES = [{ id: 'gh', title: 'GitHub', icon: '', enabled: true, widgets: [{ id: 'g', type: 'github', x: 0, y: 0, w: 12, h: 8 }] }];

async function open(page, withApp) {
  if (withApp) {
    await page.addInitScript(() => {
      window.__opened = [];
      window.Android = {
        openGitHubPullRequest: (key, repo, number) => { window.__opened.push([repo, number]); return true; },
        haptic: () => {},
      };
    });
  }
  await page.goto('/panel/');
  await page.evaluate((pages) => {
    const cfg = JSON.parse(localStorage.getItem('pb-demo-config') || 'null') || {};
    localStorage.setItem('pb-demo-config', JSON.stringify({ ...cfg, pages, rules: [], shortcuts: cfg.shortcuts || [] }));
  }, PAGES);
  await page.reload();
  await expect(page.locator('.gh-pr .rp').first()).toBeVisible();
}

test('tapping a review request opens that pull request through the app', async ({ page }) => {
  await open(page, true);
  const row = page.locator('.gh-pr', { hasText: 'api#412' });
  await expect(row).toHaveClass(/\blink\b/);
  await row.click();
  expect(await page.evaluate(() => window.__opened)).toEqual([['acme/api', 412]]);
});

test('tapping one of my pull requests opens it too', async ({ page }) => {
  await open(page, true);
  await page.locator('.gh-pr', { hasText: 'web#1281' }).click();
  expect(await page.evaluate(() => window.__opened)).toEqual([['acme/web', 1281]]);
});

test('a pull request row can be opened from the keyboard too', async ({ page }) => {
  await open(page, true);
  const row = page.locator('.gh-pr', { hasText: 'api#412' });
  await expect(row).toHaveAttribute('role', 'button');
  await row.focus();
  await page.keyboard.press('Enter');
  await page.keyboard.press(' ');
  expect(await page.evaluate(() => window.__opened)).toEqual([['acme/api', 412], ['acme/api', 412]]);
});

test('without the app the rows are not links', async ({ page }) => {
  await open(page, false);
  await expect(page.locator('.gh-pr.link')).toHaveCount(0);
  await expect(page.locator('.gh-pr[role="button"], .gh-pr[tabindex]')).toHaveCount(0);
  await page.locator('.gh-pr', { hasText: 'api#412' }).click(); // nothing to call, and nothing throws
});
