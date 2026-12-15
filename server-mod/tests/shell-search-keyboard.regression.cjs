const fs = require('node:fs'), vm = require('node:vm'), test = require('node:test'), assert = require('node:assert/strict');
const src = fs.readFileSync(__dirname + '/../../LAMPA/app/src/mc/assets/shell/shell.js', 'utf8');
const keyCode = src.slice(src.indexOf('  function setupKey('), src.indexOf('  function tile('));
const kbCode = src.slice(src.indexOf('  var KB_LAYOUTS = {'), src.indexOf('  function setupFocus(') > src.indexOf('  var KB_LAYOUTS = {')
  ? src.indexOf('  function setupFocus(') : src.indexOf('  function adoptServer('));

function makeEl(tag, cls, text) {
  const attrs = {};
  const classes = new Set((cls || '').split(/\s+/).filter(Boolean));
  return {
    tagName: (tag || 'DIV').toUpperCase(),
    _children: [],
    value: '',
    style: {},
    textContent: text || '',
    className: cls || '',
    setAttribute(k, v) { attrs[k] = String(v); },
    getAttribute(k) { return attrs[k]; },
    appendChild(c) { this._children.push(c); return c; },
    classList: {
      add(...xs) { xs.forEach(x => classes.add(x)); },
      remove(...xs) { xs.forEach(x => classes.delete(x)); },
      toggle(x, f) { if (f === undefined) f = !classes.has(x); if (f) classes.add(x); else classes.delete(x); return f; },
      contains(x) { return classes.has(x); }
    },
    set innerHTML(v) { if (v === '') this._children = []; },
    get innerHTML() { return ''; }
  };
}

function key(element, code) {
  let prevented = 0;
  const context = { state: { setupItems: [element], setupIdx: 0 }, document: { querySelector: () => null } };
  vm.createContext(context);
  vm.runInContext(keyCode, context);
  context.setupKey({ keyCode: code, preventDefault() { prevented++; } });
  return prevented;
}

test('remote OK on readonly input activates its handler without submitting natively', () => {
  let act = 0;
  assert.equal(key({ tagName: 'INPUT', readOnly: true, _act() { act++; } }, 23), 1);
  assert.equal(act, 1);
});

test('remote OK on a search category still activates its handler', () => {
  let activated = 0;
  assert.equal(key({ tagName: 'DIV', _act() { activated++; } }, 23), 1);
  assert.equal(activated, 1);
});

test('createKeyboard configures readOnly + inputmode none, types RU/EN/Shift/Num/maxLength and attaches fields', () => {
  const saved = {};
  const ctx = {
    state: { setupItems: [], setupIdx: 0 },
    el: (t, c, txt) => makeEl(t, c, txt),
    save: (k, v) => { saved[k] = v; },
    setupFocus: () => {}
  };
  vm.createContext(ctx);
  vm.runInContext(kbCode, ctx);

  const inp1 = makeEl('input');
  const inp2 = makeEl('input');
  let submits = 0;
  const kb = ctx.createKeyboard({
    input: inp1,
    defaultLayout: 'ru',
    persistLayout: true,
    open: true,
    submitLabel: 'Поиск',
    onSubmit: () => submits++
  });

  assert.equal(inp1.readOnly, true);
  assert.equal(inp1.getAttribute('inputmode'), 'none');

  const firstRu = kb.firstButton();
  assert.equal(firstRu.textContent, 'й');
  firstRu._act();
  assert.equal(inp1.value, 'й');

  // Shift uppercase then reset on attach
  const btns = kb.buttons();
  const shiftBtn = btns.find(b => b.textContent === '⇧');
  const langBtn = btns.find(b => b.textContent === 'EN');
  const numBtn = btns.find(b => b.textContent === '123');
  const bkspBtn = btns.find(b => b.textContent === '⌫');
  const goBtn = btns.find(b => b.textContent === 'Поиск');

  shiftBtn._act();
  kb.firstButton()._act();
  assert.equal(inp1.value, 'йЙ');

  // Switch to EN
  langBtn._act();
  assert.equal(saved.mc_kbl, 'en');
  assert.equal(kb.firstButton().textContent, 'q');
  kb.firstButton()._act();
  assert.equal(inp1.value, 'йЙq');

  bkspBtn._act();
  assert.equal(inp1.value, 'йЙ');

  // Switch to num and test @ symbol
  numBtn._act();
  const atBtn = kb.buttons().find(b => b.textContent === '@');
  assert.ok(atBtn, 'num layout must contain @');
  atBtn._act();
  assert.equal(inp1.value, 'йЙ@');

  // Attach second field with maxLength=6 in num mode
  kb.attach(inp2, { layout: 'num', maxLength: 6 });
  assert.equal(inp2.readOnly, true);
  for (let i = 0; i < 8; i++) kb.firstButton()._act();
  assert.equal(inp2.value.length, 6);

  goBtn._act();
  assert.equal(submits, 1);
});

test('setupManual, signInChrome and openSearch wire createKeyboard and _kbBack', () => {
  const setupManualBlock = src.slice(src.indexOf('  function setupManual('), src.indexOf('  function setupProfile('));
  const signInBlock = src.slice(src.indexOf('    function signInChrome('), src.indexOf('    if (!userContext'));
  const searchBlock = src.slice(src.indexOf('  function openSearch('), src.indexOf('  function openPerson('));

  assert.match(setupManualBlock, /createKeyboard\(/);
  assert.match(setupManualBlock, /state\._kbBack\s*=/);
  assert.match(signInBlock, /createKeyboard\(/);
  assert.match(signInBlock, /Показать пароль/);
  assert.match(signInBlock, /password\.type\s*=\s*'password'/);
  assert.match(signInBlock, /state\._kbBack\s*=/);
  assert.match(searchBlock, /createKeyboard\(/);
  assert.match(searchBlock, /persistLayout:\s*true/);
  assert.match(searchBlock, /state\._kbBack\s*=/);
});

test('lf_ card in cardEl skips TMDB badges/quality lookups and opens via __lift_open', () => {
  const cardElBlock = src.slice(src.indexOf('  function cardEl('), src.indexOf('  // ---------- «KP»'));
  assert.match(cardElBlock, /item\.lift_only/);
  assert.match(cardElBlock, /!item\.lift_only\)\s*needKp/);
  assert.match(cardElBlock, /!item\.lift_only\)\s*needQuality/);
  assert.match(cardElBlock, /window\.__lift_open/);
});

test('openSearch supports long-press cardMenu with _searchMenuSaved restore and lift_id param', () => {
  const menuCloseBlock = src.slice(src.indexOf('  function menuClose('), src.indexOf('  function showMenu('));
  const cardMenuBlock = src.slice(src.indexOf('  function cardMenu('), src.indexOf('  function startMove('));
  const setupKeyBlock = src.slice(src.indexOf('  function setupKey('), src.indexOf('  function setupRow('));

  assert.match(menuCloseBlock, /state\._searchMenuSaved/);
  assert.match(menuCloseBlock, /sv\.frag/);
  assert.match(cardMenuBlock, /it\.lift_only\s*&&\s*it\.lift_id/);
  assert.match(cardMenuBlock, /&item=/);
  assert.match(setupKeyBlock, /saveSearchForMenu\(\)/);
  assert.match(setupKeyBlock, /cardMenu\(e,\s*'search'\)/);
});
