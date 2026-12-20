const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const src = fs.readFileSync(path.resolve(__dirname, '../HomeMedia/vk.js'), 'utf8');

function loadVk(apiHandler, localTimeline) {
  const played = [];
  const urls = [];
  const act = {};
  const sandbox = {
    window: { HomeUser: { owner: { profile: { id: 'u_default', is_child: false } } } },
    location: { origin: 'http://fixture:9118' },
    localStorage: { getItem: () => '1080' },
    document: { head: { appendChild() {} }, createElement: () => ({ textContent: '' }) },
    setTimeout: () => 1,
    clearTimeout: () => {},
    encodeURIComponent,
    $: {
      ajax: (opts) => {
        urls.push(opts.url);
        return apiHandler(opts);
      }
    },
    Lampa: {
      Utils: { hash: () => '123456789' },
      Activity: { active: () => act },
      Controller: { enabled: () => ({ name: 'content' }), toggle() {} },
      Noty: { show() {} },
      Timeline: { view: () => localTimeline || null },
      Player: { play: (d) => played.push(d) },
      Listener: { follow() {} }
    }
  };
  sandbox.HomeUser = sandbox.window.HomeUser;
  sandbox.window.Lampa = sandbox.Lampa;
  vm.createContext(sandbox);
  vm.runInContext(src, sandbox);
  return { vk: sandbox.window.__vk, played, urls };
}

test('vk.js sends &h= hash to /vk/progress and falls back to local Timeline.view when not done', () => {
  const { vk, played, urls } = loadVk((opts) => {
    if (opts.url.includes('/vk/video?')) opts.success({ id: '-1_2', video: 'http://v/a.mp4', duration: 300 });
    else if (opts.url.includes('/vk/progress?')) opts.success({ position: 0, done: false });
  }, { time: 77, duration: 300, percent: 25.6 });
  vk.play('-1_2', 'Test');
  assert.ok(urls.some((u) => u.includes('/vk/progress?id=-1_2&h=123456789')), 'expected &h= in /vk/progress');
  assert.equal(played[0].home_source, 'vk');
  assert.equal(played[0].timeline.time, 77);
});

test('vk.js does NOT resurrect completed video from local Timeline.view', () => {
  const { vk, played } = loadVk((opts) => {
    if (opts.url.includes('/vk/video?')) opts.success({ id: '-1_2', video: 'http://v/a.mp4', duration: 300 });
    else if (opts.url.includes('/vk/progress?')) opts.success({ position: 0, done: true });
  }, { time: 280, duration: 300, percent: 93 });
  vk.play('-1_2', 'Done Video');
  assert.equal(played[0].timeline.time, 0);
});
