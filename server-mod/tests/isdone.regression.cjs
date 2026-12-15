const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const root = path.join(__dirname, '..', 'HomeMedia');
const kp = fs.readFileSync(path.join(root, 'KpUnified.cs'), 'utf8');
assert.match(kp, /IsDone\(double pos, double dur, double pct\)\s*=>\s*dur > 0 &&/);
assert.ok(!kp.includes(': pct >= 90;'), 'IsDone must not treat zero duration as done');

const lastPlay = fs.readFileSync(path.join(root, 'LastPlay.cs'), 'utf8');
assert.ok(lastPlay.includes('n.D > 0 && KpUnified.IsDone'), 'LastPlay requires duration for IsDone');

const tl = fs.readFileSync(path.join(root, 'TlV2.cs'), 'utf8');
assert.ok(tl.includes('else if (r.D <= 0) r.P = 0'), 'TlV2 zeroes percent without duration');

function homeStateFromCardplus() {
  const src = fs.readFileSync(path.join(root, 'cardplus.js'), 'utf8');
  const block = src.match(/if \(!window\.__home_state\)[\s\S]*?return \{ s: '', p: 0, at:[\s\S]*?\};\s*\};/)[0];
  const ctx = { window: {} };
  vm.createContext(ctx);
  vm.runInContext(block, ctx);
  return ctx.window.__home_state;
}

const homeState = homeStateFromCardplus();

for (const file of ['cardplus.js', 'kinopub.js', 'wrestling.js']) {
  const body = fs.readFileSync(path.join(root, file), 'utf8');
  assert.ok(body.includes('dur > 0 ?'), file + ' must gate done on duration');
  assert.notEqual(homeState({ time: 0, duration: 0, percent: 100 }).s, 'watched', file);
}

const cont = fs.readFileSync(path.join(root, 'continue.js'), 'utf8');
const isDoneSrc = cont.match(/function isDone\(tl\)[\s\S]*?return dur > 0[\s\S]*?;\s*}/)[0];
const ctx2 = { window: {} };
vm.createContext(ctx2);
vm.runInContext(isDoneSrc, ctx2);
assert.equal(ctx2.isDone({ time: 0, duration: 0, percent: 100 }), false);

console.log('PASS isdone zero-duration contract');
