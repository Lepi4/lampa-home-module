const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');
const { test } = require('node:test');

const root = path.resolve(__dirname, '..', '..');
const tvPath = path.join(root, 'server-mod', 'HomeMedia', 'tv.js');
const shellPath = path.join(root, 'LAMPA', 'app', 'src', 'mc', 'assets', 'shell', 'shell.js');

function loadTvEval() {
  const src = fs.readFileSync(tvPath, 'utf8');
  const m = src.match(/\(function channelSpeedBadges\(\)\s*\{[\s\S]*?\n  \}\)\(\);/);
  assert.ok(m, 'channelSpeedBadges IIFE not found in tv.js');
  const sandbox = {
    window: {},
    document: { head: { appendChild() {} }, createElement: () => ({}), querySelectorAll: () => [], querySelector: () => null },
    api: () => {},
    setInterval: () => 0,
    clearInterval: () => {},
    MutationObserver: undefined,
    isFinite,
    parseFloat,
    parseInt,
    Number,
    String,
    Math
  };
  vm.runInNewContext(m[0], sandbox);
  return sandbox.window.__homeChannelEval;
}

const { evalTorrentChannel, parseBitrateMbps, parseSeeds } = loadTvEval();

test('parseBitrateMbps handles decimals, commas, Mbps, Kbps, invalid', () => {
  assert.equal(parseBitrateMbps('12.5'), 12.5);
  assert.equal(parseBitrateMbps('12,5'), 12.5);
  assert.equal(parseBitrateMbps('12.5 Мбит/с'), 12.5);
  assert.equal(parseBitrateMbps('70.04 Mbps'), 70.04);
  assert.equal(parseBitrateMbps('800 Кбит/с'), 0.8);
  assert.equal(parseBitrateMbps('500 Kbps'), 0.5);
  assert.equal(parseBitrateMbps('--'), null);
  assert.equal(parseBitrateMbps(''), null);
  assert.equal(parseBitrateMbps(null), null);
});

test('parseSeeds handles ints, strings, null', () => {
  assert.equal(parseSeeds(70), 70);
  assert.equal(parseSeeds('15'), 15);
  assert.equal(parseSeeds('0'), 0);
  assert.equal(parseSeeds('--'), null);
  assert.equal(parseSeeds(null), null);
});

test('evalTorrentChannel channel thresholds at C=100, S=20', () => {
  assert.equal(evalTorrentChannel(0, 20, 100), null);
  assert.equal(evalTorrentChannel(50, 20, 0), null);
  assert.equal(evalTorrentChannel(NaN, 20, 100), null);

  assert.equal(evalTorrentChannel(65, 20, 100).color, 'green');
  assert.equal(evalTorrentChannel(65, 20, 100).reason, '');

  assert.equal(evalTorrentChannel(65.01, 20, 100).color, 'blue');
  assert.equal(evalTorrentChannel(65.01, 20, 100).reason, 'впритык по каналу');
  assert.equal(evalTorrentChannel(90, 20, 100).color, 'blue');

  assert.equal(evalTorrentChannel(90.01, 20, 100).color, 'yellow');
  assert.equal(evalTorrentChannel(90.01, 20, 100).reason, 'может не хватить канала');
  assert.equal(evalTorrentChannel(115, 20, 100).color, 'yellow');

  assert.equal(evalTorrentChannel(115.01, 20, 100).color, 'red');
  assert.equal(evalTorrentChannel(115.01, 20, 100).reason, 'не хватит канала');
});

test('evalTorrentChannel seed thresholds and combined reasons', () => {
  // S=0 -> red
  let r = evalTorrentChannel(10, 0, 100);
  assert.equal(r.color, 'red');
  assert.equal(r.reason, 'нет сидов');

  // S=2 -> yellow (B<=25) / red (B>25)
  r = evalTorrentChannel(25, 2, 100);
  assert.equal(r.color, 'yellow');
  assert.equal(r.reason, 'мало сидов');

  r = evalTorrentChannel(26, 2, 100);
  assert.equal(r.color, 'red');
  assert.equal(r.reason, 'очень мало сидов');

  // S<=5 -> always at least yellow regardless of bitrate
  assert.equal(evalTorrentChannel(5, 5, 100).color, 'yellow');
  assert.equal(evalTorrentChannel(5, 5, 100).reason, 'мало сидов');
  assert.equal(evalTorrentChannel(15, 3, 100).color, 'yellow');

  // S=6 -> blue (B<=15) / yellow (B>15)
  assert.equal(evalTorrentChannel(15, 6, 100).color, 'blue');
  assert.equal(evalTorrentChannel(15, 6, 100).reason, 'сидов немного');
  assert.equal(evalTorrentChannel(16, 6, 100).color, 'yellow');
  assert.equal(evalTorrentChannel(16, 6, 100).reason, 'мало сидов');

  // S=14 -> green (B<=45) / blue (B>45)
  assert.equal(evalTorrentChannel(45, 14, 100).color, 'green');
  assert.equal(evalTorrentChannel(46, 14, 100).color, 'blue');
  assert.equal(evalTorrentChannel(46, 14, 100).reason, 'сидов немного');

  // S=null -> no seed penalty
  assert.equal(evalTorrentChannel(46, null, 100).color, 'green');

  // Combined reason when both channel and seeds are bad (>=2) or equal level
  r = evalTorrentChannel(120, 2, 100);
  assert.equal(r.color, 'red');
  assert.equal(r.reason, 'очень мало сидов · не хватит канала');

  r = evalTorrentChannel(95, 5, 100);
  assert.equal(r.color, 'yellow');
  assert.equal(r.reason, 'мало сидов · может не хватить канала');
});

test('tv.js and shell.js syntax sanity', () => {
  assert.ok(fs.readFileSync(tvPath, 'utf8').includes('plugin_chspeed_ready'));
  assert.ok(fs.readFileSync(shellPath, 'utf8').includes('openChannelSpeedMenu'));
});
