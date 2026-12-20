const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const src = fs.readFileSync(path.resolve(__dirname, '../HomeMedia/teamplay.js'), 'utf8');

function loadTeamPlay(ajaxImpl) {
  const playerCalls = [];
  const noty = [];
  const sandbox = {
    window: { __home_teamplay_enabled: true },
    location: { origin: 'http://fixture:9118' },
    localStorage: { getItem: () => '1080' },
    document: {
      head: { appendChild() {} },
      body: null,
      createElement: () => ({ textContent: '', style: {}, appendChild() {} }),
      querySelectorAll: () => []
    },
    setTimeout: () => 1,
    clearTimeout: () => {},
    setInterval: () => 1,
    clearInterval: () => {},
    $: { ajax: ajaxImpl },
    Lampa: {
      Listener: { follow() {} },
      Noty: { show: (m) => noty.push(m) },
      Utils: { hash: (s) => 'h_' + s },
      Player: { play: (p) => playerCalls.push(p), callback() {} },
      Controller: { collectionAppend() {}, toggle() {} }
    }
  };
  sandbox.window.window = sandbox.window;
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox);
  return { tp: sandbox.window.HomeSrc.teamplay, playerCalls, noty };
}

test('HomeSrc.teamplay.resume uses (rec, movie, media, ok, fail, token) and calls ok()', () => {
  let reqBody = null;
  const { tp, playerCalls } = loadTeamPlay((opts) => {
    if (opts.url.endsWith('/home/tp/play')) {
      reqBody = JSON.parse(opts.data);
      opts.success({ ok: true, url: 'http://stream/1.m3u8', title: 'Test Show', label: '1080p' });
    }
  });
  let okCalled = 0, failCalled = 0;
  tp.resume(
    { season: 2, ep: 5, pos: 123 },
    { id: 42, name: 'Test Show', media_type: 'tv' },
    'tv',
    () => { okCalled++; },
    () => { failCalled++; },
    { isActive: () => true }
  );
  assert.equal(reqBody.tmdb, 42);
  assert.equal(reqBody.season, 2);
  assert.equal(reqBody.episode, 5);
  assert.equal(okCalled, 1);
  assert.equal(failCalled, 0);
  assert.equal(playerCalls[0].timeline.time, 123);
});

test('HomeSrc.teamplay.resume calls fail() on API error', () => {
  const { tp } = loadTeamPlay((opts) => {
    opts.error({ responseJSON: { error: 'tp_slots_busy' } });
  });
  let okCalled = 0, failMsg = '';
  tp.resume(
    { season: 0, ep: 0, pos: 0 },
    { id: 7, title: 'Movie', media_type: 'movie' },
    'movie',
    () => { okCalled++; },
    (why) => { failMsg = why; },
    { isActive: () => true }
  );
  assert.equal(okCalled, 0);
  assert.equal(failMsg, 'все слоты заняты');
});

test('HomeSrc.teamplay.resume aborts when token.isActive() is false', () => {
  let called = false;
  const { tp } = loadTeamPlay(() => { called = true; });
  tp.resume(
    { season: 1, ep: 1, pos: 10 },
    { id: 9, name: 'Show', media_type: 'tv' },
    'tv',
    () => {},
    () => {},
    { isActive: () => false }
  );
  assert.equal(called, false);
});

test('HomeSrc.teamplay.resume advances episode and resets pos when rec.done without rec.nxt', () => {
  let reqBody = null;
  const { tp, playerCalls } = loadTeamPlay((opts) => {
    reqBody = JSON.parse(opts.data);
    opts.success({ ok: true, url: 'http://stream/2.m3u8', title: 'Show', label: '1080p' });
  });
  tp.resume(
    { season: 2, ep: 5, pos: 2400, done: true },
    { id: 42, name: 'Show', media_type: 'tv' },
    'tv',
    () => {},
    () => {},
    { isActive: () => true }
  );
  assert.equal(reqBody.episode, 6);
  assert.equal(playerCalls[0].timeline.time, undefined);
  assert.equal(playerCalls[0].hs.src, 'teamplay');
  assert.equal(playerCalls[0].hs.ep, 6);
});
