const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const shellSrc = fs.readFileSync(path.join(__dirname, '../../LAMPA/app/src/mc/assets/shell/shell.js'), 'utf8');
const kinopubSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/kinopub.js'), 'utf8');

function makeNode(tag, cls, text) {
  const attrs = {};
  const node = {
    tagName: tag.toUpperCase(),
    className: cls || '',
    textContent: text || '',
    innerHTML: '',
    children: [],
    classList: {
      add: c => { if (!node.className.split(' ').includes(c)) node.className = (node.className + ' ' + c).trim(); },
      remove: c => { node.className = node.className.split(' ').filter(x => x && x !== c).join(' '); },
      toggle: (c, f) => (f ? node.classList.add(c) : node.classList.remove(c))
    },
    appendChild: ch => { node.children.push(ch); return ch; },
    setAttribute: (k, v) => { attrs[k] = v; },
    getAttribute: k => attrs[k],
    removeAttribute: k => { delete attrs[k]; },
    querySelector: () => null,
    querySelectorAll: () => []
  };
  return node;
}

function loadShellFns() {
  const needCalls = [], goCalls = [], menuCalls = [], apiCalls = [], qcacheCalls = [];
  const infoBox = makeNode('div', 'hidden');
  const startKey = shellSrc.indexOf('  function infoOn()');
  const endKey = shellSrc.indexOf('  function rebuildNav()', shellSrc.indexOf('  function fillRow('));
  const snippet = shellSrc.slice(startKey, endKey);

  const ctx = {
    state: { server: 'http://192.168.1.80:9118', profile: 'u_default', nav: [], r: 0, c: 0, dev: { mc_info: '1' } },
    MC: { info: () => true },
    $: id => (id === 'info' ? infoBox : makeNode('div')),
    document: {
      createElement: tag => makeNode(tag),
      body: makeNode('body'),
      querySelector: () => null
    },
    el: (tag, cls, text) => makeNode(tag, cls, text),
    deferPoster: (img, src) => { img._deferredSrc = src; },
    releasePosters: () => {},
    b64url: s => s,
    dateLabel: () => '',
    fmtDur: () => '',
    updateBadges: () => { needCalls.push('updateBadges'); },
    qcache: item => { qcacheCalls.push(item); return ''; },
    needKp: () => needCalls.push('kp'),
    needAl: () => needCalls.push('al'),
    needLf: () => needCalls.push('lf'),
    needQuality: () => needCalls.push('quality'),
    isAnimeLike: () => false,
    lampaGo: payload => goCalls.push(JSON.parse(payload)),
    menuShow: (t, items) => menuCalls.push({ t, items }),
    menuClose: () => {},
    api: url => apiCalls.push(url),
    writeApi: url => apiCalls.push(url),
    setFocus: () => {},
    rebuildNav: () => {},
    setTimeout: fn => { fn(); return 1; },
    clearTimeout: () => {}
  };
  vm.createContext(ctx);
  vm.runInContext(
    shellSrc.slice(shellSrc.indexOf('  var infoT = null'), shellSrc.indexOf('  // ---------- фокус и навигация ----------')) +
    '\n' +
    shellSrc.slice(shellSrc.indexOf('  function cardMenu('), shellSrc.indexOf('  // Режим перемещения:')) +
    '\n' +
    shellSrc.slice(shellSrc.indexOf('  function cardEl('), shellSrc.indexOf('  // ---------- «KP» и качество')) +
    '\n' +
    shellSrc.slice(shellSrc.indexOf('  function strHash('), shellSrc.indexOf('  function rebuildNav(')),
    ctx
  );
  return { ctx, needCalls, goCalls, menuCalls, apiCalls, qcacheCalls, infoBox };
}

test('shell.js requests caps=collections in /home/shell/config', () => {
  assert.match(shellSrc, /\/home\/shell\/config\?dev=.*&caps=collections/);
});

test('kinopub.js openSection bypasses ensureAuth for collection: mode', () => {
  assert.match(kinopubSrc, /\/\^collection:\//);
});

test('collection cardKey, sig, cardEl, cardMenu, showInfo, and fillRow behave cleanly', () => {
  const { ctx, needCalls, goCalls, menuCalls, apiCalls, qcacheCalls, infoBox } = loadShellFns();
  const item = {
    id: 5152,
    title: 'По произведениям Стивена Кинга',
    backdrop_path: '/lwFKeONj.jpg',
    items_count: 90,
    username: 'admin',
    is_collection: true,
    media_type: 'collection'
  };
  const row = { id: 'collections', title: 'Подборки', style: 'wide', _box: makeNode('div', 'hidden'), _strip: makeNode('div') };

  assert.equal(ctx.cardKey(item), 'collection:5152');
  assert.notEqual(ctx.sig([item]), ctx.sig([{ ...item, items_count: 91 }]));
  assert.equal(ctx.colWord(1), 'тайтл');
  assert.equal(ctx.colWord(2), 'тайтла');
  assert.equal(ctx.colWord(5), 'тайтлов');
  assert.equal(ctx.colWord(21), 'тайтл');

  const card = ctx.cardEl(item, row);
  assert.equal(needCalls.length, 0);
  const pic = card.children[0];
  assert.equal(pic.children[0]._deferredSrc, 'http://192.168.1.80:9118/tmdb/img/t/p/w500/lwFKeONj.jpg');
  assert.ok(pic.children.some(ch => ch.className === 'dur' && ch.textContent === '90 тайтлов'));

  card._act();
  assert.equal(goCalls.length, 1);
  assert.match(goCalls[0].js, /__kp_section/);
  assert.match(goCalls[0].arg, /collection:5152/);

  ctx.cardMenu({ _item: item, _act: () => {} }, 'collections');
  assert.equal(apiCalls.length, 0);
  assert.equal(menuCalls.length, 1);
  assert.deepEqual(Array.from(menuCalls[0].items, x => x[0]), ['Открыть', 'Закрыть']);

  ctx.infoOn = () => true;
  ctx.showInfo(item);
  assert.equal(qcacheCalls.length, 0);
  assert.match(infoBox.innerHTML, /Подборка · 90 тайтлов/);
  assert.doesNotMatch(infoBox.innerHTML, /Фильм/);

  ctx.fillRow(row, [item], false);
  assert.equal(row._strip.children.length, 1);
  assert.equal(row._strip.children.some(ch => ch._all), false);
});
