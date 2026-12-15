'use strict';
// No network or production storage: run the actual TLSync closure in a VM.
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const assert = require('node:assert/strict');
const { test } = require('node:test');
const sourcePath = process.env.TLSYNC_SOURCE || path.join(__dirname, '../HomeMedia/tv.js');
const source = fs.readFileSync(sourcePath, 'utf8').replace(/\r\n/g, '\n');
const startAt = source.indexOf('  (function tlsync() {');
const endAt = source.indexOf('\n  })();', startAt);
assert(startAt >= 0 && endAt > startAt, 'TLSync closure not found');
const closure = source.slice(startAt, endAt) + `
globalThis.probe = {
  push, pull, drain, cycle,
  state: () => S && JSON.parse(JSON.stringify(S.peek())),
  memory: () => JSON.parse(JSON.stringify(memCapture)),
  edit: edit => S.change(edit)
};
})();`;

function fixture({ data = {}, disk = {}, fault = {} } = {}) {
  data = JSON.parse(JSON.stringify(data));
  let clock = 10000;
  const requests = [], timers = [];
  const localStorage = {
    getItem(key) {
      if (fault.read) throw Error('Storage read failure');
      return disk[key] ?? null;
    },
    setItem(key, value) {
      if (fault.write) throw Error('Storage write failure');
      disk[key] = value;
    },
    removeItem(key) { delete disk[key]; }
  };
  const Lampa = {
    Account: { Permit: {} },
    Storage: { get: () => data },
    Timeline: {
      update(p) {
        if (fault.apply) throw Error('Timeline apply failure');
        if (!p.received) p.updated = clock;
        data[p.hash] = { time: Math.round(p.time), duration: Math.round(p.duration),
          percent: p.percent, updated: p.updated };
      }
    }
  };
  const context = {
    window: { Lampa }, Lampa, localStorage, BASE: 'http://fixture',
    Date: { now: () => clock }, hashCard: () => ({ 123: '42_tv' }),
    $: { ajax: request => requests.push(request) },
    setTimeout: (fn, ms) => { timers.push({ fn, ms }); return timers.length; },
    clearTimeout() {}, setInterval() {}, document: { addEventListener() {} }
  };
  vm.createContext(context);
  vm.runInContext(closure, context, { filename: sourcePath });
  return { api: context.probe, data, disk, fault, requests, timers,
    clock: value => { clock = value; },
    local: (time, percent = time / 10) => Lampa.Timeline.update({ hash: '123', time, duration: 1000, percent }) };
}
function pull(x, rows = [], epoch = '4') {
  x.api.pull();
  x.requests.at(-1).success({ epoch, rows });
}
function sent(x) { return JSON.parse(x.requests.at(-1).data); }
function ack(x, status, reason) {
  const request = x.requests.at(-1);
  request.success({ success: true, results: JSON.parse(request.data).map(row =>
    ({ h: row.h, event: row.event, status, reason })) });
}
function serverRow(overrides = {}) {
  return { h: '123', u: 9000, s: 3000, t: 200, d: 1000, p: 20, event: '9000:1', ...overrides };
}
function withEmergency() {
  const x = fixture({ fault: { apply: true } });
  pull(x, [serverRow()]);
  x.fault.apply = false;
  x.fault.write = true;
  x.local(800);
  assert.equal(x.api.memory()['123'].t, 800);
  return x;
}

test('distinct actions in the same millisecond survive an earlier ACK; retry keeps event', () => {
  const x = fixture(); pull(x); x.local(500); x.api.push();
  const first = sent(x)[0];
  x.local(600);
  const second = x.api.state().pending['123'];
  assert.notEqual(first.event, second.event);
  ack(x, 'accepted');
  assert.equal(x.api.state().pending['123'].event, second.event);
  x.api.push(); assert.equal(sent(x)[0].event, second.event);
  assert.equal(sent(x)[0].t, 600);
});
test('late invalid cannot reject a newer same-time action', () => {
  const x = fixture(); pull(x); x.local(500); x.api.push(); x.local(600);
  const newer = x.api.state().pending['123'].event;
  ack(x, 'invalid', 'bad_position_range');
  assert.equal(x.api.state().pending['123'].event, newer);
  assert.equal(x.api.state().rejected['123'], undefined);
});
test('explicit action does not reuse the legacy event hint', () => {
  const x = fixture(); pull(x);
  x.api.edit(s => { s.evHint['123'] = { u: 10000, e: '10000:10000', s: '10000' }; });
  x.local(500);
  assert.notEqual(x.api.state().pending['123'].event, '10000:10000');
});
test('drain cannot overwrite an emergency action while storage is unavailable', () => {
  const x = withEmergency();
  x.api.drain();
  assert.equal(x.data['123'].time, 800);
  assert.equal(x.api.memory()['123'].t, 800);
  assert.ok(x.api.state().projection['123']);
});
test('storage recovery flushes the original packet before sending', () => {
  const x = withEmergency(), event = x.api.memory()['123'].event;
  x.fault.write = false;
  x.api.push();
  assert.equal(sent(x)[0].event, event);
  assert.equal(sent(x)[0].t, 800);
  assert.equal(x.api.state().projection['123'], undefined);
  assert.equal(x.api.memory()['123'], undefined);
});
test('cycle saves emergency state before an older projection is drained', () => {
  const x = withEmergency(); x.fault.write = false;
  x.api.cycle();
  assert.equal(x.data['123'].time, 800);
  assert.equal(x.api.state().pending['123'].t, 800);
  assert.equal(x.api.state().projection['123'], undefined);
});
test('incoming reply does not consume a cursor when emergency state cannot be saved', () => {
  const x = withEmergency();
  pull(x, [serverRow({ u: 11000, s: 4000 })]);
  assert.equal(x.api.state().cursor, 3000);
  assert.equal(x.data['123'].time, 800);
});
test('incoming reply compares against emergency state after storage recovers', () => {
  const x = withEmergency(); x.fault.write = false;
  pull(x, [serverRow({ s: 4000 })]);
  assert.equal(x.api.state().pending['123'].t, 800);
  assert.equal(x.data['123'].time, 800);
});
test('unsaved emergency packets are not sent directly over the network', () => {
  const x = withEmergency(), count = x.requests.length;
  x.api.push();
  assert.equal(x.requests.length, count);
  assert.ok(x.api.memory()['123']);
});
test('emergency merge does not replace a newer durable pending action', () => {
  const x = withEmergency(); x.fault.write = false;
  x.api.edit(s => { s.pending['123'] = { h: '123', u: 20000, t: 900, d: 1000,
    p: 90, event: '10000:20001', session: '10000', c: '42_tv' }; });
  x.api.push();
  assert.equal(sent(x)[0].t, 900);
  assert.equal(x.api.memory()['123'], undefined);
});
test('older server action with a new revision cannot revive terminal invalid', () => {
  const x = fixture(); pull(x); x.local(-5, 80); x.api.push();
  ack(x, 'invalid', 'bad_position_range');
  pull(x, [serverRow()]);
  assert.ok(x.api.state().rejected['123']);
  const count = x.requests.length; x.api.push(); assert.equal(x.requests.length, count);
  const restarted = fixture({ disk: x.disk, data: x.data });
  pull(restarted); const count2 = restarted.requests.length;
  restarted.api.push(); assert.equal(restarted.requests.length, count2);
});
test('lower event at equal u cannot remove terminal invalid', () => {
  const x = fixture(); pull(x); x.local(-5, 80); x.api.push(); ack(x, 'invalid', 'bad_position_range');
  pull(x, [serverRow({ u: 10000, event: '10000:1' })]);
  assert.ok(x.api.state().rejected['123']);
});
test('new explicit action removes terminal invalid with a new event', () => {
  const x = fixture(); pull(x); x.local(-5, 80); x.api.push();
  const old = sent(x)[0].event; ack(x, 'invalid', 'bad_position_range');
  x.local(600); x.api.push();
  assert.notEqual(sent(x)[0].event, old);
  assert.equal(x.api.state().rejected['123'], undefined);
});
test('newer authoritative server action can replace terminal invalid', () => {
  const x = fixture(); pull(x); x.local(-5, 80); x.api.push(); ack(x, 'invalid', 'bad_position_range');
  pull(x, [serverRow({ u: 11000, event: '11000:1' })]);
  assert.equal(x.api.state().rejected['123'], undefined);
  assert.equal(x.data['123'].time, 200);
});
test('failed incoming projection survives restart and an empty delta', () => {
  const x = fixture({ fault: { apply: true } }); pull(x, [serverRow()]);
  assert.ok(x.api.state().projection['123']);
  const restarted = fixture({ disk: x.disk });
  assert.equal(restarted.data['123'].time, 200);
  assert.equal(restarted.api.state().projection['123'], undefined);
  pull(restarted); assert.equal(restarted.data['123'].time, 200);
});
test('failed atomic ACK retains both pending and previous known on disk', () => {
  const x = fixture(); pull(x); x.local(500); x.api.push();
  x.fault.write = true; ack(x, 'accepted');
  const raw = JSON.parse(x.disk[Object.keys(x.disk).find(k => k.startsWith('home_tl_sync_v2_'))]);
  assert.equal(raw.pending['123'].t, 500);
  assert.equal(raw.known['123'], undefined);
});
test('an authoritative full snapshot removes a previously confirmed absent mark without resurrection', () => {
  const x = fixture(); pull(x, [serverRow()]); pull(x, [], '5');
  assert.equal(x.data['123'].percent, 0);
  assert.ok(x.api.state().absent['123']);
  const count = x.requests.length; x.api.push(); assert.equal(x.requests.length, count);
});
