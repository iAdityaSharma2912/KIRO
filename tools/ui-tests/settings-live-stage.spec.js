const { test, expect } = require('@playwright/test');

// #889: with the live preview left on (pb-stage = live), the settings script must still finish loading, so the
// sidebar keeps switching sections and the preview still gets the panel.
test('settings page loads and navigates with the live preview stage saved', async ({ page }) => {
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  await page.addInitScript(() => {
    try { localStorage.setItem('pb-stage', 'live'); } catch (_) {}
  });
  await page.goto('/settings/');
  await expect(page.locator('#previewBox iframe')).toHaveCount(1);
  await expect(page.locator('#stageSeg [data-v="live"]')).toHaveClass(/\bon\b/);
  await page.locator('nav a[href="#general"]').click();
  await expect(page.locator('section#general')).toHaveClass(/\bon\b/);
  await expect(page.locator('section#pages')).not.toHaveClass(/\bon\b/);
  await page.locator('nav a[href="#pages"]').click();
  await expect(page.locator('section#pages')).toHaveClass(/\bon\b/);
  expect(errors).toEqual([]);
});
