// MQTT actions on the MQTT widget (#732): buttons, toggles and sliders defined on the computer. The phone sends only an
// action's id (a slider also its number), only with the widget's control option on (off by default), and "ask first" (on
// by default) needs a second tap. The demo plays the agent: it checks the widget, and a toggle's or slider's state key
// takes the new state, as a device reporting it back would.
const { test, expect } = require('@playwright/test');

const ACTIONS = [
  { id: 'door', name: 'Open the door', kind: 'button', topic: 'home/door/set', payload: 'OPEN' },
  { id: 'bell', name: 'Bell', kind: 'button', topic: 'home/bell', payload: 'RING', askFirst: false },
  { id: 'lamp', name: 'Lamp', kind: 'toggle', topic: 'home/lamp/set', payload: 'ON', payloadOff: 'OFF', stateKey: 'lamp-state', askFirst: false },
  { id: 'dim', name: 'Dimmer', kind: 'slider', topic: 'home/dim/set', payload: '{value}', stateKey: 'dim-level', range: { min: 0, max: 100, step: 5 } },
  { id: 'nolist', name: 'Not listed', kind: 'button', topic: 'x/y', payload: 'z' },
];

const config = (options) => ({
  night: { enabled: false }, rules: [], shortcuts: [],
  display: { language: 'en' },
  mqtt: { enabled: true, host: 'broker.local', actions: ACTIONS },
  pages: [{ id: 'one', title: 'One', widgets: [{ id: 'mq', type: 'mqtt', x: 0, y: 0, w: 6, h: 6, options }] }],
});

async function open(page, options) {
  await page.goto('/panel/');
  await page.evaluate((c) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); }, config(options));
  await page.reload();
  // every action request the panel sends, with what it carried
  await page.evaluate(() => {
    const inner = window.fetch;
    window.__sent = [];
    window.fetch = (input, init) => {
      const url = String(input);
      if (url.includes('/api/mqtt/action/')) window.__sent.push(url.slice(url.indexOf('/api/mqtt/action/') + '/api/mqtt/action/'.length));
      return inner(input, init);
    };
  });
}

const widget = (page) => page.locator('.w-mqtt');
const sent = (page) => page.evaluate(() => window.__sent);
const push = (page, key, value) => page.evaluate(([k, v]) => fetch('/api/push/' + k, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(v) }), [key, value]);

test('without the control option the widget shows no action, and the phone gets none', async ({ page }) => {
  await open(page, { actions: 'door, lamp, dim' });
  await expect(widget(page).locator('.mq-state')).toHaveClass(/connected/);
  await expect(widget(page).locator('.mq-acts')).toBeHidden();
  expect(await page.evaluate(async () => (await import('/panel/main.js')).cfg.mqttActions ?? null)).toBeNull();
});

test('the phone gets the listed actions by id and name, never their topics or messages', async ({ page }) => {
  await open(page, { actions: 'door, lamp, dim', control: true });
  const actions = await page.evaluate(async () => (await import('/panel/main.js')).cfg.mqttActions);
  expect(actions.map((a) => a.id)).toEqual(['door', 'lamp', 'dim']);
  expect(JSON.stringify(actions)).not.toMatch(/"topic"|"payload"|"payloadOff"|home\/|"OPEN"|"retain"|"qos"/);
  await expect(widget(page).locator('.mq-btn')).toHaveCount(2);
  await expect(widget(page).locator('.mq-slider')).toHaveCount(1);
});

test('a button asks first: the first tap arms it, the second sends its id once', async ({ page }) => {
  await open(page, { actions: 'door', control: true });
  const door = widget(page).locator('.mq-btn').first();
  await expect(door).toContainText('Open the door');
  await door.click();
  await expect(door).toHaveClass(/armed/);
  await expect(door).toContainText('Tap again to send');
  expect(await sent(page)).toEqual([]);
  await door.click();
  await expect.poll(() => sent(page)).toEqual(['door?widget=one%2Fmq']); // the id, and the widget that asks
  await expect(door).not.toHaveClass(/armed/);
});

test('an armed button stays armed when a new value redraws the widget', async ({ page }) => {
  await open(page, { actions: 'door', control: true, keys: 'hall-temp' });
  const door = widget(page).locator('.mq-btn').first();
  await door.click();
  await push(page, 'hall-temp', { value: 30, unit: '°C' });
  await expect(widget(page).locator('.mq-v')).toHaveText('30°C');
  await expect(door).toHaveClass(/armed/);
  await door.click();
  await expect.poll(() => sent(page)).toEqual(['door?widget=one%2Fmq']);
});

test('an armed button disarms by itself after a few seconds', async ({ page }) => {
  await open(page, { actions: 'door', control: true });
  const door = widget(page).locator('.mq-btn').first();
  await door.click();
  await expect(door).toHaveClass(/armed/);
  await expect(door).not.toHaveClass(/armed/, { timeout: 6000 });
  await door.click(); // a new first tap, not the second one
  expect(await sent(page)).toEqual([]);
});

test('without ask first one tap sends', async ({ page }) => {
  await open(page, { actions: 'bell', control: true });
  await widget(page).locator('.mq-btn').first().click();
  await expect.poll(() => sent(page)).toEqual(['bell?widget=one%2Fmq']);
});

test('a toggle shows its state from the pushed value and switches it', async ({ page }) => {
  await open(page, { actions: 'lamp', control: true });
  const lamp = widget(page).locator('.mq-btn.toggle');
  await expect(lamp.locator('.mq-as')).toHaveText('—'); // no state yet
  await push(page, 'lamp-state', 'OFF');
  await expect(lamp.locator('.mq-as')).toHaveText('Off');
  await lamp.click();
  await expect.poll(() => sent(page)).toEqual(['lamp?widget=one%2Fmq']); // the id only: the agent decides on or off
  await expect(lamp).toHaveClass(/on/);
  await expect(lamp.locator('.mq-as')).toHaveText('On');
});

test('a toggle whose state is not known says so', async ({ page }) => {
  await open(page, { actions: 'lamp', control: true });
  await widget(page).locator('.mq-btn.toggle').click();
  await expect(page.locator('.toast')).toContainText('The state of this toggle is not known yet.');
});

test('a slider asks first, then sends its number, and shows the state that comes back', async ({ page }) => {
  await open(page, { actions: 'dim', control: true });
  const slider = widget(page).locator('.mq-slider');
  const range = slider.locator('input[type=range]');
  await range.evaluate((el) => { el.value = '40'; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); });
  await expect(slider).toHaveClass(/armed/);
  await expect(slider.locator('.mq-go')).toHaveText('Send 40');
  expect(await sent(page)).toEqual([]);
  await slider.locator('.mq-go').click();
  await expect.poll(() => sent(page)).toEqual(['dim?widget=one%2Fmq&value=40']);
  await expect(slider.locator('.mq-sv')).toHaveText('40');
  await expect(slider.locator('.mq-go')).toBeHidden();
});

test('a slider touched without moving keeps following its state', async ({ page }) => {
  await open(page, { actions: 'dim', control: true });
  const slider = widget(page).locator('.mq-slider');
  await push(page, 'dim-level', 20);
  await expect(slider.locator('.mq-sv')).toHaveText('20');
  // a tap on the thumb that does not move it: no change event, nothing to send
  await slider.locator('input[type=range]').evaluate((el) => {
    el.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }));
    el.dispatchEvent(new PointerEvent('pointerup', { bubbles: true }));
  });
  await push(page, 'dim-level', 60);
  await expect(slider.locator('.mq-sv')).toHaveText('60');
  expect(await sent(page)).toEqual([]);
});

test('a slider with a fine step shows the number it sends', async ({ page }) => {
  await page.goto('/panel/');
  const c = { night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en' },
    mqtt: { enabled: true, host: 'b', actions: [{ id: 'fine', name: 'Fine', kind: 'slider', topic: 'a/b', payload: '{value}', range: { min: 0, max: 1, step: 0.01 } }] },
    pages: [{ id: 'one', title: 'One', widgets: [{ id: 'mq', type: 'mqtt', x: 0, y: 0, w: 6, h: 4, options: { actions: 'fine', control: true } }] }] };
  await page.evaluate((cfg) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(cfg)); }, c);
  await page.reload();
  const slider = page.locator('.w-mqtt .mq-slider');
  await slider.locator('input[type=range]').evaluate((el) => { el.value = '0.04'; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); });
  await expect(slider.locator('.mq-sv')).toHaveText('0.04');
  await expect(slider.locator('.mq-go')).toHaveText('Send 0.04');
});

test('a slider whose lowest value has more decimals than its step shows them too', async ({ page }) => {
  await page.goto('/panel/');
  const c = { night: { enabled: false }, rules: [], shortcuts: [], display: { language: 'en' },
    mqtt: { enabled: true, host: 'b', actions: [{ id: 'q', name: 'Quarter', kind: 'slider', topic: 'a/b', payload: '{value}', range: { min: 0.25, max: 5, step: 0.5 } }] },
    pages: [{ id: 'one', title: 'One', widgets: [{ id: 'mq', type: 'mqtt', x: 0, y: 0, w: 6, h: 4, options: { actions: 'q', control: true } }] }] };
  await page.evaluate((cfg) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(cfg)); }, c);
  await page.reload();
  const slider = page.locator('.w-mqtt .mq-slider');
  await slider.locator('input[type=range]').evaluate((el) => { el.value = '1.25'; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); });
  await expect(slider.locator('.mq-sv')).toHaveText('1.25');
  await expect(slider.locator('.mq-go')).toHaveText('Send 1.25');
});

