const { test, expect } = require('@playwright/test');

// A Claude Code question the phone can answer (Settings: "Answer Claude Code's questions on the phone") shows its
// choices as buttons, and a field for a typed answer only with the second switch: it drops the "Answer it in the
// terminal" line and posts the answer. A question without choices still points to the terminal.
const CHOICES_CARD = { kind: 'question', tool: 'Claude has a question',
  detail: 'Framework: Which framework?\n  • React — Component library\n  • Vue',
  options: [{ value: 'React', label: 'React', description: 'Component library' }, { value: 'Vue', label: 'Vue' }],
  project: 'shop', cwd: '/home/me/work/shop' };

async function open(page) {
  await page.goto('/panel/');
  await expect(page.locator('.w').first()).toBeVisible();
  // the answers the panel posts, as the agent would receive them
  await page.evaluate(() => {
    window.__posted = [];
    const real = window.fetch;
    window.fetch = (url, init) => {
      if (String(url).includes('/approvals/') && init?.method === 'POST') window.__posted.push(String(url));
      return real(url, init);
    };
  });
}
const posted = (page) => page.evaluate(() => window.__posted.map((u) => new URL(u, location.href).searchParams.toString()));

test('a question with choices is answered with a tap, without the terminal line', async ({ page }) => {
  await open(page);
  await page.evaluate((c) => window.PhoneBoxDemo.ask(c), CHOICES_CARD);
  const card = page.locator('#approval');
  await expect(card).toBeVisible();
  await expect(card.locator('#apTime')).toHaveText('');
  await expect(card.getByRole('button', { name: 'Allow' })).toBeHidden();
  await expect(card.locator('#apCustom')).toBeHidden(); // no typed answer without its switch
  await card.locator('#apChoices').getByRole('button', { name: /Vue/ }).click();

  await expect(card).toBeHidden();
  expect(await posted(page)).toEqual(['decision=answer&value=Vue']);
});

test('with typed answers on, a typed answer is sent as an answer', async ({ page }) => {
  await open(page);
  await page.evaluate((c) => window.PhoneBoxDemo.ask(c), { ...CHOICES_CARD, custom: true });
  const card = page.locator('#approval');
  await expect(card.locator('#apTime')).toHaveText('');
  await card.locator('#apCustomText').fill('deny');
  await card.getByRole('button', { name: 'Send' }).click();

  await expect(card).toBeHidden();
  expect(await posted(page)).toEqual(['decision=answer&value=deny']);
});

test('a question without choices still points to the terminal', async ({ page }) => {
  await open(page);
  await page.evaluate((c) => window.PhoneBoxDemo.ask(c), { kind: 'question', tool: 'Claude has a question',
    detail: 'A?\n\nB?', project: 'shop' });
  const card = page.locator('#approval');
  await expect(card).toBeVisible();
  await expect(card.locator('#apTime')).toHaveText('Answer it in the terminal on your PC');
  await expect(card.getByRole('button', { name: 'Got it' })).toBeVisible();
});

test('typed answers are offered only while answering questions is on', async ({ page }) => {
  await page.goto('/settings/#general');
  const answer = page.locator('[data-bind="claude.answerQuestions"]');
  const typed = page.locator('#claudeTypedAnswers');
  await expect(answer).not.toBeChecked();
  await expect(typed).toBeHidden();
  await answer.check();
  await expect(typed).toBeVisible();
  await expect(typed).toContainText('A typed answer is text Claude Code acts on');
  await answer.uncheck();
  await expect(typed).toBeHidden();
});
