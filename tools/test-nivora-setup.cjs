const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const assets = path.join(__dirname, '../android/app/src/main/assets/www');
const profile = JSON.parse(fs.readFileSync(path.join(assets, 'nivora-profile.json'), 'utf8'));
const scripts = profile.pages.flatMap(page => page.widgets)
  .flatMap(widget => [...(widget.options?.html || '').matchAll(/<script[^>]*>([\s\S]*?)<\/script>/gi)]);
for (const [, source] of scripts) new vm.Script(source);
assert.equal(profile.pages.length, 13);
assert.equal(profile.pages[0].id, 'home');
assert.ok(!profile.pages.flatMap(page => page.widgets).some(widget => widget.type === 'command'));
assert.ok(profile.shortcuts.some(shortcut => shortcut.id === 'nivora-pc-action'));
const assistantSource = profile.pages.find(page => page.id === 'kiro-assistant').widgets[0].options.html;
const planner = assistantSource.slice(assistantSource.indexOf('function planAction('), assistantSource.indexOf('function startAction('));
const plan = new vm.Script(planner + '\nplanAction').runInNewContext();
assert.equal(plan('Open Edge and search Charizard').text, 'Charizard');
assert.equal(plan('Search the web for Charizard').text, 'Charizard');
assert.equal(plan('Open File Manager and create a new document named addy.txt').text, 'addy.txt');
assert.equal(plan('Open File Manager and create a new document named ../addy.txt').error.startsWith('Give one filename'), true);
assert.equal(plan('On YouTube play Never Gonna Give You Up').type, 3);
assert.equal(plan('Type hello from my phone').type, 4);
assert.equal(plan("Don't create a file named addy.txt"), null);

const elements = Object.fromEntries(['dashboardName', 'assistantName', 'homeStyle', 'palette'].map(name => [name, { value: '' }]));
const form = { elements };
const dialog = {
  open: false,
  showModal() { this.open = true; },
  close() { this.open = false; }
};
const dom = { nivoraForm:form, nivoraSetup:dialog, productName:{}, personalize:{}, nivoraLater:{}, nivoraDone:{}, nivoraSetupError:{} };
const document = {
  documentElement: { dataset: {} },
  getElementById: id => dom[id],
  createElement: () => ({textContent:'',get innerHTML(){return this.textContent.replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;');}})
};
const environment = {
  window:{}, document, fetch:async () => ({ok:true,json:async () => profile}),
  FormData: class { get(key) { return elements[key].value; } }
};
vm.runInNewContext(fs.readFileSync(path.join(assets, 'nivora-setup.js'), 'utf8'), environment);

async function run() {
  const setup = environment.window.NivoraSetup;
  const original = {lan:{enabled:false},pages:[{id:'placeholder'}],display:{}};
  let saves = 0;
  const save = async () => { saves++; return true; };
  setup.sync(original, save);
  assert.equal(dialog.open, true);
  elements.dashboardName.value = 'My Dashboard';
  elements.assistantName.value = 'Pip <3';
  elements.homeStyle.value = 'quiet';
  elements.palette.value = 'dusk';
  await form.onsubmit({preventDefault(){}});
  assert.equal(saves, 1);
  assert.equal(dialog.open, false);
  assert.equal(original.pages.length, 13);
  assert.equal(original.display.pageBar, 'hidden');
  assert.equal(original.display.theme, 'midnight');
  assert.equal(original.lan.enabled, false);
  assert.match(original.pages[0].widgets[0].options.html, /\.desk-pet,canvas\{display:none\}/);
  const assistant = original.pages.find(page => page.id === 'kiro-assistant');
  assert.equal(assistant.title, 'Pip <3');
  assert.match(assistant.widgets[0].options.html, /<h1 data-nivora-title>Pip &lt;3<\/h1>/);
  original.pages.push({id:'custom-page',widgets:[]});
  setup.sync(original, save);
  assert.equal(document.title, 'My Dashboard · Settings');
  dom.personalize.onclick();
  elements.homeStyle.value = 'scenery';
  await form.onsubmit({preventDefault(){}});
  assert.ok(original.pages.some(page => page.id === 'custom-page'));
  assert.doesNotMatch(original.pages[0].widgets[0].options.html, /\.desk-pet,canvas\{display:none\}/);
  console.log('Starter profile, first run, safe names, theme, and returning preferences passed.');
}
run().catch(error => { console.error(error); process.exitCode=1; });
