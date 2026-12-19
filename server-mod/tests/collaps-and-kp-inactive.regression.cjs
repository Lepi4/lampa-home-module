const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const continueSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/continue.js'), 'utf8');
const kinopubSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/kinopub.js'), 'utf8');

test('continue.js registers Collaps source, voices, srcq, and resume handler', () => {
  assert.match(continueSrc, /collaps:\s*'Collaps'/);
  assert.match(continueSrc, /collaps:\s*'\.view--collaps'/);
  assert.match(continueSrc, /\/home\/collaps\/resolve/);
  assert.match(continueSrc, /\/home\/collaps\/play/);
  assert.match(continueSrc, /window\.HomeSrc\.collaps\s*=/);
  assert.match(continueSrc, /window\.__kp_inactive\s*\?/);
});

test('kinopub.js sets kpInactive on expired/unassigned sub and skips lookup/has', () => {
  const start = kinopubSrc.indexOf('  function dayWord(');
  const end = kinopubSrc.indexOf('  // Lampa Media Center:', start);
  assert.ok(start > 0 && end > start);
  const removed = [];
  const ctx = {
    BASE: 'http://server:9118',
    window: {},
    $: sel => ({
      remove: () => removed.push(sel),
      before: () => {},
      first: () => ({ before: () => {}, append: () => {}, length: 0 }),
      text: () => ({}),
      length: 0
    }),
    setTimeout: () => 1,
    clearTimeout: () => {}
  };
  ctx.$.ajax = () => {};
  vm.createContext(ctx);
  vm.runInContext(kinopubSrc.slice(start, end), ctx);

  ctx.paintSub({ state: 'unassigned', has: false });
  assert.equal(ctx.window.__kp_inactive, true);

  ctx.paintSub({ state: 'active', has: true, days: 0, fresh_for_ms: 10000 });
  assert.equal(ctx.window.__kp_inactive, true);

  ctx.paintSub({ state: 'active', has: true, days: 15, fresh_for_ms: 10000 });
  assert.equal(ctx.window.__kp_inactive, false);

  assert.match(kinopubSrc, /if \(!kpInactive\) lookupKp\(/);
  assert.match(kinopubSrc, /if \(kpInactive\) return;/);
});
