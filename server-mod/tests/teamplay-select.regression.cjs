'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

// 1. Validate teamplay.js parses cleanly and uses TT / TT+ badges + TV.TEAM button
const tpJs = fs.readFileSync(path.join(__dirname, '..', 'HomeMedia', 'teamplay.js'), 'utf8');
new vm.Script(tpJs, { filename: 'teamplay.js' });
assert.ok(tpJs.includes("'TT+'"), 'teamplay.js must render TT+ badge');
assert.ok(tpJs.includes("'TT'"), 'teamplay.js must render TT badge');
assert.ok(tpJs.includes('view--teamplay'), 'teamplay.js must mount .view--teamplay button');
assert.ok(tpJs.includes('window.HomeSrc.teamplay'), 'teamplay.js must register HomeSrc.teamplay');
assert.ok(tpJs.includes('/home/tp/heartbeat'), 'teamplay.js must heartbeat slot lease');
assert.ok(tpJs.includes('/home/tp/stop'), 'teamplay.js must release slot lease on stop');

// 2. Validate TeamPlayStore.cs invariants (SelectVariant rule: <= cap, prefer rus, first on tie)
const storeCs = fs.readFileSync(path.join(__dirname, '..', 'HomeMedia', 'TeamPlayStore.cs'), 'utf8');
assert.ok(storeCs.includes('CREATE TABLE IF NOT EXISTS tp_auth'), 'missing tp_auth table');
assert.ok(storeCs.includes('CREATE TABLE IF NOT EXISTS tp_catalog'), 'missing tp_catalog table');
assert.ok(storeCs.includes('public static TpVariant SelectVariant'), 'missing SelectVariant');
assert.ok(storeCs.includes('return pool.FirstOrDefault(v => v.Height == maxH);'), 'SelectVariant must pick FIRST on tie');
assert.ok(storeCs.includes('return int.TryParse(raw, out int v) && v >= 1 && v <= 10 ? v : 2;'), 'default max_slots must be 2');

// 3. Validate TeamPlayController.cs exposes all required routes
const ctrlCs = fs.readFileSync(path.join(__dirname, '..', 'HomeMedia', 'TeamPlayController.cs'), 'utf8');
for (const route of [
  'teamplay.js', 'home/tp/has', 'home/tp/item', 'home/tp/play', 'home/tp/heartbeat', 'home/tp/stop',
  'home/admin/teamplay', 'home/admin/teamplay/pair', 'home/admin/teamplay/logout',
  'home/admin/teamplay/scan', 'home/admin/teamplay/slots/release', 'home/admin/teamplay/device'
]) {
  assert.ok(ctrlCs.includes(`Route("${route}")`), `missing route: ${route}`);
}

console.log('teamplay-select.regression: PASS');
