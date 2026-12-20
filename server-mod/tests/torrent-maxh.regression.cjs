'use strict';
const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const vm = require('node:vm');

const tvSrc = fs.readFileSync(path.join(__dirname, '..', 'HomeMedia', 'tv.js'), 'utf8');
const match = tvSrc.match(/    function height\(r\) \{[\s\S]*?\n    function isHdr\(r\) \{[\s\S]*?\n    \}/);
assert.ok(match, 'missing height/isHdr in tv.js');

const ctx = {};
vm.createContext(ctx);
vm.runInContext(match[0], ctx);
const { height, isHdr } = ctx;

// 4K detection matrix
for (const title of [
  'Movie 2024 2160p WEB-DL',
  'Movie 2024 4K UHD',
  'Movie 2024 4К WEB-DL',
  'Movie_2024_4K_WEB-DL',
  'Movie 2024 2160p_HDR',
  'Movie 2024 2160p60',
  'Movie 2024 2160pHDR',
  'Movie 2024 3840x2160',
  'Movie 2024 4K60',
  'Movie 2024 4096×2160'
]) {
  assert.equal(height({ Title: title }), 2160, `expected 2160 for: ${title}`);
}

// 1080p / non-4K
assert.equal(height({ Title: 'Movie 2024 1080p WEB-DL' }), 1080);
assert.equal(height({ Title: 'Movie 2024 FHD 1920x1080' }), 1080);
assert.equal(height({ Title: 'Zone 1080p' }), 1080);
assert.equal(height({ Title: 'Movie 2024 720p HDTV' }), 720);
assert.equal(height({ Title: 'Movie 2024 DVDRip' }), 0);

// r.quality / r.info.quality
assert.equal(height({ Title: 'Unknown', quality: 2160 }), 2160);
assert.equal(height({ Title: 'Unknown', info: { quality: 2160 } }), 2160);
assert.equal(height({ Title: 'Unknown', info: { quality: '1080' } }), 1080);

// ffprobe: array, object, single-quoted, double-quoted
assert.equal(height({ Title: 'X', ffprobe: [{ width: 3840, height: 1606 }] }), 2160);
assert.equal(height({ Title: 'X', ffprobe: { width: 1920, height: 804 } }), 1080);
assert.equal(height({ Title: 'X', ffprobe: "[{'width': 3840, 'height': 2160}]" }), 2160);
assert.equal(height({ Title: 'X', ffprobe: '[{"width": 3840, "height": 2160}]' }), 2160);

// HDR detection (must NOT false-positive on HDRip / DVDRip / DVD)
for (const title of [
  'Movie 2024 1080p HDR',
  'Movie 2024 1080p HDR10+',
  'Movie 2024 1080p Dolby Vision',
  'Movie 2024 1080p DV',
  'Movie 2024 1080p DoVi'
]) {
  assert.equal(isHdr({ Title: title }), true, `expected HDR for: ${title}`);
}
for (const title of [
  'Movie 2024 HDRip 720p',
  'Movie 2024 DVDRip',
  'Movie 2024 DVD5',
  'Movie 2024 1080p WEB-DL SDR'
]) {
  assert.equal(isHdr({ Title: title }), false, `expected non-HDR for: ${title}`);
}
assert.equal(isHdr({ Title: 'Plain', videotype: 'hdr' }), true);
assert.equal(isHdr({ Title: 'Plain', videotype: 'sdr' }), false);

// profile-start.js shares home_maxh_v1
const ps = fs.readFileSync(path.join(__dirname, '..', '..', 'LAMPA', 'app', 'src', 'main', 'assets', 'profile-start.js'), 'utf8');
assert.ok(ps.includes('home_maxh_v1'), 'profile-start.js must include home_maxh_v1 in shared');

console.log('torrent-maxh.regression: PASS');
