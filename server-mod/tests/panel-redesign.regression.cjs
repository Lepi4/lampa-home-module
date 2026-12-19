'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const html = fs.readFileSync(path.join(__dirname, '..', 'HomeMedia', 'panel.html'), 'utf8');

// 1. Valid UTF-8 & no replacement char
assert.ok(!html.includes('\uFFFD'), 'panel.html contains replacement char');

// 2. Inline script parses cleanly
const scriptMatch = html.match(/<script>([\s\S]*?)<\/script>/);
assert.ok(scriptMatch, 'missing inline <script>');
new vm.Script(scriptMatch[1], { filename: 'panel.html' });

// 3. 6 compact tabs & persistence
for (const tabId of ['overview', 'people', 'kinopub', 'catalog', 'media', 'system']) {
  assert.ok(html.includes(`['${tabId}',`), `missing tab ${tabId}`);
}
assert.ok(html.includes("sessionStorage.getItem('home_panel_tab')"), 'missing tab persistence');
assert.ok(html.includes('makeTabs(main)'), 'missing makeTabs call');

// 4. Separate CUB proxy row & sequential "Проверить все"
assert.ok(html.includes("['tmdb_api', 'tmdb_images', 'cub', 'kinopub', 'youtube', 'jacred', 'rollback']"), 'missing separate proxy target rows incl. cub');
assert.ok(html.includes("text: 'Проверить все'"), 'missing check-all button');
assert.ok(html.includes('chain = chain.then(function () { return testOne(s); });'), 'check-all must run sequentially');

// 5. Sparkline must NOT rely on clientWidth (0 when hidden tab)
const sparkMatch = html.match(/function spark\(samples\) \{[\s\S]*?\n  \}/);
assert.ok(sparkMatch, 'missing spark()');
assert.ok(!sparkMatch[0].includes('clientWidth'), 'spark() must use SVG viewBox without clientWidth');
assert.ok(sparkMatch[0].includes('viewBox'), 'spark() must set viewBox');

// 6. New UI modules & observability
for (const needle of [
  '/home/admin/lift',
  '/home/admin/online',
  '/home/admin/online/probe',
  '/home/admin/cub/test',
  '/home/admin/cub/clear',
  '/home/admin/availability',
  '/home/admin/availability/clear',
  '/home/admin/profile-rows?profile_id=',
  'kp_inactive',
  'subscription_days',
  'ago(slot.observed)',
  'epg_bytes',
  'torrents_count',
  'active_torrents',
  'RAM контейнера',
  'ROW_TITLES',
  'Продолжить просмотр',
  'Подборки',
  'sha256'
]) {
  assert.ok(html.includes(needle), `missing panel.html feature: ${needle}`);
}

console.log('panel-redesign.regression: PASS');
