const fs = require('fs'), path = require('path'), vm = require('vm'), test = require('node:test'), assert = require('node:assert/strict');
const dir = path.join(__dirname, '../HomeMedia');

function fixture(maxHeight = 0) {
  const owner = { token: 'fixture', profile: { id: 'u_default', is_admin: true, is_child: false } };
  const activity = {}, requests = [], dialogs = [], launched = [], timers = [], fail = [];
  const window = { HomeSrc: {}, __home_lift_enabled: true, appready: true, HomeUser: { owner }, AndroidJS: { liftVersion: () => 2 }, location: { origin: 'http://fixture' } };
  const Lampa = {
    Activity: { active: () => activity }, Noty: { show: s => fail.push(s) }, Listener: { follow() { } },
    Controller: { enabled: () => ({ name: 'full_start' }), toggle() { } },
    Select: { show: d => dialogs.push(d) }, Android: { openPlayer: (url, data) => launched.push({ url, data }) }
  };
  Lampa.Player = { play: d => Lampa.Android.openPlayer(d.url, d) };
  window.Lampa = Lampa;
  function $() { return {}; } $.extend = Object.assign; $.ajax = r => { r.abort = () => { }; requests.push(r); return r; };
  const ctx = {
    window, Lampa, HomeSrc: window.HomeSrc, HomeUser: window.HomeUser, AndroidJS: window.AndroidJS,
    location: window.location, $, BASE: 'http://fixture', setInterval: f => timers.push(f), clearInterval() { }, setTimeout() { }, Date,
    localStorage: { getItem: (k) => k === 'home_maxh_v1' ? String(maxHeight) : null },
    registerHashes() { }, getMaxH: () => maxHeight, getAfr: () => true
  };
  vm.createContext(ctx);
  vm.runInContext(fs.readFileSync(path.join(dir, 'lift-flow.js'), 'utf8'), ctx); ctx.LiftFlow = window.LiftFlow;
  vm.runInContext(fs.readFileSync(path.join(dir, 'lift.js'), 'utf8'), ctx); ctx.HomeLift = window.HomeLift;
  vm.runInContext(fs.readFileSync(path.join(dir, 'LiftBeforeNative.js'), 'utf8'), ctx);
  window.__home_prepare_progress = (d, ok) => { d.timeline.time = 345; d.timeline.duration = 1000; ok(); };
  let tv = fs.readFileSync(path.join(dir, 'tv.js'), 'utf8'), a = tv.indexOf('  (function playerExtras() {'), b = tv.indexOf('\n  })();', a);
  vm.runInContext(tv.slice(a, b) + '\n  })();', ctx); timers.forEach(f => f());

  function reply(suffix, data) {
    const r = requests.find(x => !x.replied && x.url.includes(suffix));
    assert.ok(r, 'request ' + suffix); r.replied = true; r.success(data); return r;
  }
  const descriptor = (url, proto = 'dash', qh = 2160) => ({
    source: 'lift', codec: proto === 'hls' ? 'h264' : 'vp9', protocol: proto,
    mime: proto === 'hls' ? 'application/x-mpegURL' : 'application/dash+xml', quality_height: qh,
    profile_id: 'u_default', identity: 'movie-42', card: '42_movie', hash: '111', item: 99,
    edition: 'e1', binding_revision: 'r1', video: url,
    voices: [{ name: 'Дубляж', representation_id: proto === 'hls' ? null : '0' }],
    selected_voice: { name: 'Дубляж', representation_id: proto === 'hls' ? null : '0' },
    representations: proto === 'hls' ? [] : [{ id: '10', width: 3840, height: 2160, codecs: 'vp09.00.50.08' }]
  });
  function startMovie(rec) {
    window.HomeLift.open({ id: 42, title: 'Fixture' }, 'movie', rec || null, () => { }, s => fail.push(s));
    reply('/home/lift/item?media=movie&tmdb=42', { matched: true, item: 99, last_voice: 'Дубляж', seasons: [] });
    reply('/home/lift/resolve', descriptor('https://media.example/old.mpd'));
  }
  return { window, requests, dialogs, launched, fail, reply, descriptor, startMovie };
}

test('Movie launches straight to auto-resume without modal or duplicate resolve when compatible and fresh', () => {
  const f = fixture(0); f.startMovie();
  assert.equal(f.dialogs.length, 0);
  f.reply('/home/lift/position-context', { compatible: true });
  assert.equal(f.dialogs.length, 0);
  assert.equal(f.launched.length, 1);
  assert.equal(f.launched[0].url, 'https://media.example/old.mpd');
  assert.equal(JSON.parse(f.launched[0].data.tl_meta)[0].r.voice_name, 'Дубляж');
});

test('Incompatible position-context shows modal and performs fresh resolve', () => {
  const f = fixture(0); f.startMovie();
  f.reply('/home/lift/position-context', { compatible: false });
  assert.equal(f.dialogs.length, 1);
  f.dialogs[0].onSelect({ decision: 'resume' });
  f.reply('/home/lift/resolve', f.descriptor('https://media.example/fresh.mpd', 'dash', 2160));
  assert.equal(f.launched.length, 1);
  assert.equal(f.launched[0].url, 'https://media.example/fresh.mpd');
  assert.equal(f.launched[0].data.max_height, 2160);
});

test('Lift respects 720p max_height and HLS fallback without overwriting max_height to 1080', () => {
  const f = fixture(720);
  window = f.window;
  f.window.HomeLift.open({ id: 42, title: 'Fixture' }, 'movie');
  f.reply('/home/lift/item?media=movie&tmdb=42', { matched: true, item: 99, last_voice: null, seasons: [] });
  f.reply('/home/lift/resolve', f.descriptor('https://media.example/master.m3u8', 'hls', 720));
  f.reply('/home/lift/position-context', { compatible: true });
  assert.equal(f.dialogs.length, 0);
  assert.equal(f.launched.length, 1);
  assert.equal(f.launched[0].data.max_height, 720);
  assert.equal(f.launched[0].data.home_mime, 'application/x-mpegURL');
  assert.equal(f.launched[0].data.lift_voice_rep, undefined);
});

test('no_stream_matching_quality shows quality error and never opens bindTitle for admin', () => {
  const f = fixture(1080);
  const errors = [];
  f.window.HomeLift.open({ id: 42, title: 'Fixture' }, 'movie', null, null, (m) => errors.push(m));
  f.reply('/home/lift/item?media=movie&tmdb=42', { matched: false, reason: 'no_stream_matching_quality', item: 99, candidates: [] });
  assert.equal(f.dialogs.length, 0);
  assert.equal(f.launched.length, 0);
  assert.ok(errors.some(e => e.includes('1080p+')));
});

test('Series shows Seasons -> Episodes tree and launches chosen episode with last_voice', () => {
  const f = fixture(1080);
  f.window.HomeLift.open({ id: 42, name: 'Series' }, 'tv');
  f.reply('/home/lift/item?media=tv&tmdb=42', {
    matched: true, item: 99, last_voice: 'LostFilm',
    seasons: [
      { season: 1, title: 'Сезон 1', watched_count: 8, total_count: 8, episodes: [{ season: 1, episode: 1, title: 'S1E1', watched: true, hash: '1' }] },
      { season: 2, title: 'Сезон 2', watched_count: 1, total_count: 8, episodes: [
        { season: 2, episode: 1, title: 'S2E1', watched: true, hash: '2' },
        { season: 2, episode: 2, title: 'S2E2', watched: false, hash: '3' }
      ] }
    ]
  });
  // Season picker
  assert.equal(f.dialogs.length, 1);
  assert.equal(f.dialogs[0].items[0].title, '✓ Сезон 1');
  assert.equal(f.dialogs[0].items[1].selected, true);
  f.dialogs.shift().onSelect(f.dialogs.length ? null : { seasonObj: { season: 2, title: 'Сезон 2', episodes: [
    { season: 2, episode: 1, title: 'S2E1', watched: true, hash: '2' },
    { season: 2, episode: 2, title: 'S2E2', watched: false, hash: '3' }
  ] } });
  // Episode picker
  assert.equal(f.dialogs.length, 1);
  assert.equal(f.dialogs[0].items[1].selected, true);
  f.dialogs.shift().onSelect({ ep: { season: 2, episode: 2 } });
  const resolveReq = f.requests.find(x => x.url.endsWith('/home/lift/resolve'));
  assert.equal(JSON.parse(resolveReq.data).season, 2);
  assert.equal(JSON.parse(resolveReq.data).episode, 2);
  assert.equal(JSON.parse(resolveReq.data).voice_name, 'LostFilm');
});

test('Continue after completed episode advances to next episode', () => {
  const f = fixture(1080);
  f.window.HomeLift.open({ id: 42, name: 'Series' }, 'tv', { season: 1, ep: 1, done: true, voice_name: 'LostFilm' });
  f.reply('/home/lift/item?media=tv&tmdb=42', {
    matched: true, item: 99,
    seasons: [{ season: 1, episodes: [{ season: 1, episode: 1 }, { season: 1, episode: 2 }] }]
  });
  const resolveReq = f.requests.find(x => x.url.endsWith('/home/lift/resolve'));
  assert.equal(JSON.parse(resolveReq.data).episode, 2);
});

test('Administrator can 1-click bind title when auto-match returns not_found', () => {
  const f = fixture(1080);
  f.window.HomeLift.open({ id: 42, title: 'Fixture' }, 'movie');
  f.reply('/home/lift/item?media=movie&tmdb=42', { matched: false, candidates: [{ id: 99, name: 'Fixture', year: 2026 }] });
  f.dialogs.shift().onSelect({ candidate: { id: 99 } });
  const bindReq = f.requests.find(x => x.url.endsWith('/home/lift/bind-title'));
  assert.equal(JSON.parse(bindReq.data).item, 99);
});

test('profile switch during resume dialog prevents resolve and native launch', () => {
  const f = fixture(); f.startMovie(); f.reply('/home/lift/position-context', { compatible: false });
  const before = f.requests.length; f.window.HomeUser.owner = { profile: { id: 'other' }, token: 'other' };
  f.dialogs[0].onSelect({ decision: 'resume' });
  assert.equal(f.requests.length, before); assert.equal(f.launched.length, 0);
});

test('cancelled Lift request cannot launch after reply arrives', () => {
  const f = fixture(); f.startMovie(); f.window.HomeLift.cancel();
  f.reply('/home/lift/position-context', { compatible: true });
  assert.equal(f.dialogs.length, 0); assert.equal(f.launched.length, 0);
});

test('Lift-only series showSeasons includes My Series watchlist toggle using in_my', () => {
  const f = fixture(1080);
  f.window.HomeLift.open({ id: 'lf_99', name: 'Lift Only Show', media_type: 'tv' }, 'tv');
  const twoSeasons = [
    { season: 1, title: 'Сезон 1', watched_count: 0, total_count: 1, episodes: [{ season: 1, episode: 1, title: 'E1', watched: false }] },
    { season: 2, title: 'Сезон 2', watched_count: 0, total_count: 1, episodes: [{ season: 2, episode: 1, title: 'E1', watched: false }] }
  ];
  f.reply('/home/lift/item?media=tv&item=99', { matched: true, item: 99, in_my: false, seasons: twoSeasons });
  assert.equal(f.dialogs.length, 1);
  const toggleItem = f.dialogs[0].items.find(x => x.toggleMy);
  assert.ok(toggleItem, 'toggleMy action must be present');
  assert.match(toggleItem.title, /Добавить в «Мои сериалы»/);
  f.dialogs.shift().onSelect(toggleItem);
  const toggleReq = f.requests.find(x => x.url.includes('/kp/watchlist/toggle') && x.url.includes('item=99'));
  assert.ok(toggleReq, 'toggle request must pass item=99');
  f.reply(toggleReq.url, { on: true });

  assert.equal(f.dialogs.length, 1);
  const removeItem = f.dialogs[0].items.find(x => x.toggleMy);
  assert.match(removeItem.title, /В «Моих сериалах» \(убрать\)/);

  // Single-season Lift-only series must also expose toggleMy directly inside showEpisodes
  f.dialogs.length = 0;
  f.window.HomeLift.open({ id: 'lf_100', name: 'One Season Lift', media_type: 'tv' }, 'tv');
  f.reply('/home/lift/item?media=tv&item=100', {
    matched: true, item: 100, in_my: false,
    seasons: [{ season: 1, title: 'Сезон 1', watched_count: 0, total_count: 1, episodes: [{ season: 1, episode: 1, title: 'E1', watched: false }] }]
  });
  assert.equal(f.dialogs.length, 1);
  const epToggle = f.dialogs[0].items.find(x => x.toggleMy);
  assert.ok(epToggle, 'single-season showEpisodes must expose toggleMy');
});
