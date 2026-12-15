const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const test = require('node:test');
const vm = require('node:vm');

const source = fs.readFileSync(path.join(__dirname, '../HomeMedia/kinopub.js'), 'utf8');
const helpers = source.slice(source.indexOf('  function kinoWebUrl('), source.indexOf('  // «Продолжить» из карточки'));

test('managed Chrome settings display the device status without starting legacy activation', () => {
  const requests = [], notices = [];
  const activity = {}, owner = {};
  let legacy = 0;
  const context = {
    BASE: 'http://fixture', HomeUser: { owner },
    Lampa: { Activity: { active: () => activity }, Noty: { show: text => notices.push(text) } },
    $: { ajax: options => requests.push(options) },
    openSettings() {}, ensureAuth() { legacy++; }
  };
  context.window = { HomeUser: context.HomeUser };
  const begin = source.indexOf('  function openKinopubMenu(');
  vm.createContext(context);
  vm.runInContext(source.slice(begin, source.indexOf('  var ICON', begin)), context);
  for (const [result, message] of [
    [{ state: 'login_required' }, 'Кинопаб не активирован'],
    [{ state: 'active' }, 'Сессия подтверждена'],
    [{ state: 'unknown' }, 'Сессия требует подтверждения']
  ]) {
    context.openKinopubMenu();
    const request = requests.shift();
    assert.equal(request.url, 'http://fixture/kp/chrome/session');
    request.success(result);
    assert.equal(notices.pop(), message);
  }
  context.openKinopubMenu();
  requests.shift().error({ status: 503 });
  assert.equal(legacy, 0);
  context.openKinopubMenu();
  requests.shift().error({ status: 404 });
  assert.equal(legacy, 1);
  context.openKinopubMenu();
  context.HomeUser.owner = {};
  requests.shift().error({ status: 404 });
  assert.equal(legacy, 1);
});
const tracks = [
  { index: 1, lang: 'rus', codec: 'aac', type: { title: 'Многоголосый' }, author: { title: 'LostFilm <test>' } },
  { index: 2, lang: 'ukr', codec: 'aac' },
  { index: 3, lang: 'eng', codec: 'aac' },
  { index: 4, lang: 'rus', codec: 'AC-3' },
  { index: 5, lang: 'ru', codec: 'E-AC-3' },
  { index: 6, lang: 'ru-RU', codec: 'aac', type: { title: 'Дубляж' } }
];

test('Chrome catalogue waits for a pending result and cancels after profile change', () => {
  const requests = [];
  const timers = [];
  const activity = { activity: {} };
  const context = {
    window: { HomeUser: { owner: {} } },
    Lampa: { Activity: { active: () => activity } },
    API: '/kp/api/', hdr: () => ({}),
    $: { ajax: options => requests.push(options) },
    setTimeout: fn => timers.push(fn)
  };
  vm.createContext(context);
  vm.runInContext(source.slice(source.indexOf('  function get('), source.indexOf('  function post(')), context);
  const received = [];
  context.get('items/17247', result => received.push(result));
  requests[0].success({ pending: true }, 'success', { status: 202 });
  assert.equal(received.length, 0);
  timers.shift()();
  requests[1].success({ item: { id: 17247 } }, 'success', { status: 200 });
  assert.equal(received[0].item.id, 17247);
  context.get('items/17247', result => received.push(result));
  requests[2].success({ pending: true }, 'success', { status: 202 });
  context.window.HomeUser.owner = {};
  timers.shift()();
  assert.equal(requests.length, 3);
});

test('opening KinoPub details shares one job and Back or leaving cancels the waiter', () => {
  const requests = [];
  const card = { id: 123, kp_id: 42, title: 'Family series' };
  const first = { activity: {} };
  let active = first;
  let back;
  let shown = 0;
  const context = {
    window: {}, Lampa: { Activity: { active: () => active }, Noty: { show() {} } },
    baseCtrl: () => 'content', currentCard: null,
    showKinoPreparation: (_, cancel) => { back = cancel; return () => {}; },
    get: (path, done, failed, timeout, needed) => requests.push({ path, done, needed }),
    showLoaded() { shown++; }
  };
  const start = source.indexOf('  var pendingItemOpen');
  vm.createContext(context);
  vm.runInContext(source.slice(source.indexOf('  function validTmdbId('), source.indexOf('  function kinoAudioTracks(')), context);
  vm.runInContext(source.slice(source.indexOf('  function kinoCatalogTmdb('), source.indexOf('  function withKinoSeason(')), context);
  vm.runInContext(source.slice(start, source.indexOf('  function showLoaded', start)), context);
  context.openItem(card);
  context.openItem(card);
  assert.equal(requests.length, 1);
  assert.equal(requests[0].path, 'items/42?catalog_season=0&catalog_tmdb=123&catalog_media=movie&catalog_title=Family%20series');
  active = { activity: {} };
  assert.equal(requests[0].needed(), false);
  active = first;
  context.openItem(card);
  assert.equal(requests.length, 2);
  assert.equal(requests[1].needed(), true);
  back();
  assert.equal(requests[1].needed(), false);
  requests[1].done({ item: {} });
  assert.equal(shown, 0);
  context.openItem(card);
  assert.equal(requests[2].needed(), true);
  requests[2].done({ item: {} });
  assert.equal(shown, 1);
});

function setup(child, external = false) {
  const requests = [];
  const played = [];
  const notices = [];
  const activity = {};
  let menu, onClose;
  const $ = () => ({ text: value => ({ html: () => value.replaceAll('<', '&lt;').replaceAll('>', '&gt;') }) });
  $.extend = Object.assign;
  $.ajax = options => requests.push(options);
  const context = {
    window: { HomeUser: { owner: { profile: { is_child: child } } } },
    Lampa: { Activity: { active: () => activity }, Timeline: { view: hash => ({ hash, time: 87 }) },
      Select: { show: options => { menu = options; } }, Noty: { show: message => notices.push(message) },
      Player: { callback: cb => { onClose = cb; } } },
    $, BASE: 'http://lampac', currentCard: { id: 123 },
    nativeHash: (item, season, video) => season * 100 + video.number,
    splitTitle: title => ({ ru: title }), hdr: () => ({}), externalPlayer: () => external,
    startPositionPush() {}, stopPositionPush() {},
    startPlay: (list, index, options) => played.push({ list, index, options })
  };
  context.HomeUser = context.window.HomeUser;
  vm.createContext(context);
  vm.runInContext(helpers, context);
  vm.runInContext(source.slice(source.indexOf('  function kinoCatalogTmdb('), source.indexOf('  window.HomeSrc.kinopub =')), context);
  return { context, requests, played, notices, menu: () => menu, close: () => onClose() };
}

test('movie starts without an audio menu, preserving the preferred voice for the HLS master', () => {
  const t = setup(false);
  t.context.openKinoAudio({ id: 128776 }, 0, { number: 1, audios: tracks }, () => {}, false, 6, undefined, t.context.currentCard);
  assert.equal(t.menu(), undefined);
  assert.match(t.requests[0].url, /\/kp\/playback\/start\?id=128776&season=0&episode=1&voice=6&serial=false&position_ms=87000&restart=false&allow_ac3=false&tmdb=123$/);
  t.requests[0].success({ ticket: 'a'.repeat(64) });
  assert.match(t.played[0].list[0].url, /\/kp\/stream\/[a-f0-9]{64}\/0\/1\/6\/index\.m3u8$/);
  assert.equal(t.played[0].options.home_player, true);
  assert.equal(t.played[0].options.home_source, 'kinopub');
  t.close();
  assert.match(t.requests[1].url, /\/kp\/playback\/stop\?ticket=/);
});

test('series resumes the exact episode and keeps adjacent seasons in the native playlist', () => {
  const t = setup(false);
  let back = false;
  const episode = { number: 1 };
  const item = { id: 101377, seasons: [{ number: 1, episodes: [{ number: 8 }] }, { number: 2, episodes: [episode] }] };
  t.context.openKinoAudio(item, 2, episode, () => { back = true; }, false, undefined, undefined, t.context.currentCard);
  assert.match(t.requests[0].url, /id=101377&season=2&episode=1&voice=0&serial=true&position_ms=87000&restart=false&allow_ac3=false&tmdb=123$/);
  t.requests[0].success({ ticket: 'b'.repeat(64) });
  assert.equal(t.played[0].index, 1);
  assert.equal(t.played[0].list[1].timeline.time, 87);
  assert.deepEqual(JSON.parse(t.played[0].options.tl_meta).map(x => x.id), ['tv-123-s1e8', 'tv-123-s2e1']);
  t.close();
  assert.equal(back, true);
});

test('playing the final episode loads only its missing successor season for the native playlist', () => {
  const t = setup(false);
  const ep = { number: 8 };
  const item = { id: 42, capture_card: true, seasons: [
    { number: 1, episodes: [{ number: 7 }, ep] },
    { number: 2, episodes: [], first_episode: 1 },
    { number: 3, episodes: [], first_episode: 1 }
  ] };
  const details = [];
  t.context.get = (path, done) => details.push({ path, done });
  t.context.openKinoAudio(item, 1, ep, () => {}, false, undefined, undefined, t.context.currentCard);
  assert.equal(details.length, 1);
  assert.equal(details[0].path, 'items/42?catalog_season=2&catalog_tmdb=123&catalog_media=tv');
  assert.equal(t.requests.length, 0);
  details[0].done({ item: { seasons: [{ number: 2, episodes: [{ number: 1 }, { number: 2 }] }] } });
  assert.equal(details.length, 1);
  t.requests[0].success({ ticket: 'f'.repeat(64), capture_pilot: true });
  assert.deepEqual(JSON.parse(t.played[0].options.tl_meta).map(x => x.id),
    ['tv-123-s1e7', 'tv-123-s1e8', 'tv-123-s2e1', 'tv-123-s2e2']);
});

function recoverableCard() {
  const t = setup(false);
  let modal, backs = 0;
  class Element {
    constructor() { this.items = []; this.events = {}; }
    text(value) { this.label = value; return this; }
    attr() { return this; }
    on(events, fn) { this.events[events] = fn; return this; }
    empty() { this.items = []; }
    append(...items) { this.items.push(...items); }
    add() { return this; }
    find() { return { first: () => [] }; }
    val(value) { if (arguments.length) { this.value = value; return this; } return this.value; }
  }
  const $ = () => new Element();
  $.ajax = t.context.$.ajax;
  $.extend = Object.assign;
  t.context.$ = $;
  t.context.baseCtrl = () => 'content';
  t.context.Lampa.Controller = { toggle() {}, collectionSet() {} };
  t.context.Lampa.Modal = { open: opts => { modal = opts; }, close: () => { modal = null; } };
  const episode = { number: 2, audios: tracks };
  const item = { id: 101377, seasons: [{ number: 3, episodes: [episode] }] };
  t.context.playKinoEpisode(item, 3, episode, { index: 6 }, () => { backs++; }, true);
  const launch = t.requests.shift();
  launch.error({ responseJSON: { error: 'browser_login' } });
  t.requests.shift().success({ assigned: true, sign_in: true, revision: 12, max_height: 1080,
    state: 'login_required', can_recover: true });
  assert.deepEqual(JSON.parse(t.requests[0].data), { action: 'pending', revision: 12 });
  t.requests.shift().success({ state: 'no_challenge' });
  assert.deepEqual(JSON.parse(t.requests[0].data), { action: 'recover', revision: 12 });
  return { ...t, launch, modal: () => modal, backs: () => backs,
    press(label) { modal.html.items.find(x => x.label === label).events['click hover:enter']({ preventDefault() {} }); } };
}

test('card recovery uses the same episode, voice and restart mode after confirmation and quality change', () => {
  const t = recoverableCard();
  t.requests.shift().success({ state: 'code_required', challenge: 'a'.repeat(48) });
  t.modal().html.items[0].val('123456');
  t.press('Подтвердить');
  assert.equal(JSON.parse(t.requests[0].data).code, '123456');
  t.requests.shift().success({ state: 'active' });
  assert.equal(t.requests.length, 0);
  t.press('До 4K');
  assert.deepEqual(JSON.parse(t.requests[0].data), { action: 'quality', maxHeight: 2160, applyNow: true, revision: 12 });
  t.requests.shift().success({ error: 'chrome_4k_unconfirmed' });
  assert.equal(t.requests.length, 0);
  t.press('До 4K');
  t.requests.shift().success({ max_height: 2160, quality_4k: 'confirmed' });
  const retried = t.requests.shift();
  assert.equal(retried.url, t.launch.url);
  retried.success({ ticket: 'f'.repeat(64), capture_pilot: true });
  assert.equal(t.played[0].list[0].home_start_mode, 'restart');
  assert.equal(t.backs(), 0);
});

test('Back cancels a late sign-in challenge and leaves playback stopped', () => {
  const t = recoverableCard();
  t.modal().onBack();
  assert.equal(t.backs(), 1);
  t.requests.shift().success({ state: 'code_required', challenge: 'b'.repeat(48) });
  assert.deepEqual(JSON.parse(t.requests.shift().data), { action: 'cancel', revision: 12, challenge: 'b'.repeat(48) });
  assert.equal(t.requests.length, 0);
  assert.equal(t.played.length, 0);
});

test('1080p can be chosen after the code without activating 4K', () => {
  const t = recoverableCard();
  t.requests.shift().success({ state: 'code_required', challenge: 'a'.repeat(48) });
  assert.equal(t.modal().html.items.some(x => x.label === 'До 1080p'), false);
  t.modal().html.items[0].val('123456');
  t.press('Подтвердить');
  t.requests.shift().success({ state: 'active' });
  t.press('До 1080p');
  assert.deepEqual(JSON.parse(t.requests[0].data), { action: 'quality', maxHeight: 1080, applyNow: false, revision: 12 });
  t.requests.shift().success({max_height: 1080});
  assert.equal(t.requests.shift().url, t.launch.url);
});

test('one eligible track starts without a menu', () => {
  const t = setup(false, true);
  const episode = { number: 9, audios: tracks.slice(0, 5) };
  t.context.openKinoAudio({ id: 101377, seasons: [{ number: 1, episodes: [episode] }] }, 1, episode, () => {});
  assert.equal(t.menu(), undefined);
  assert.match(t.requests[0].url, /season=1&episode=9&voice=1/);
  t.requests[0].success({ ticket: 'c'.repeat(64) });
  assert.equal(t.played[0].options.home_player, true);
  assert.equal(t.played[0].list[0].home_source, 'kinopub');
});

test('preparation displays local stages, stops polling on Back and releases a late ticket', () => {
  const t = setup(false);
  let modal, backs = 0, message, timer;
  const status = { 0: {}, text(value) {
    if (value === undefined) return message;
    message = value;
    return this;
  } };
  t.context.window.crypto = { getRandomValues: bytes => bytes.fill(66) };
  t.context.setTimeout = cb => { timer = cb; return 1; };
  t.context.clearTimeout = () => { timer = null; };
  const make = () => status;
  make.ajax = t.context.$.ajax;
  t.context.$ = make;
  t.context.Lampa.Modal = {
    open(options) { modal = options; },
    render() { return modal && { find: () => modal.html }; },
    close() { modal = null; }
  };
  t.context.openKinoAudio({ id: 42 }, 0, { number: 1 }, () => { backs++; });
  assert.ok(modal);
  assert.match(t.requests[0].url, /&attempt=42(?:42){15}$/);
  timer();
  assert.equal(t.requests[1].url, t.context.BASE + '/kp/playback/preparation?attempt=' + '42'.repeat(16));
  t.requests[1].success({ stage: 'card' });
  t.requests[1].complete({ status: 200 });
  assert.equal(message, 'Открываем карточку фильма…');
  modal.onBack();
  assert.equal(modal, null);
  assert.equal(backs, 1);
  assert.equal(timer, null);
  t.requests[1].success({ stage: 'video' });
  assert.equal(message, 'Открываем карточку фильма…');
  t.requests[0].success({ ticket: 'f'.repeat(64), capture_pilot: true });
  assert.equal(t.played.length, 0);
  assert.match(t.requests[2].url, /\/kp\/playback\/stop\?ticket=f{64}$/);
});

test('configured movie opens from card with the card title and canonical progress identity', () => {
  const t = setup(false);
  t.context.currentCard.title = 'The Odyssey';
  const video = { number: 1 };
  t.context.openKinoAudio({ id: 128776, capture_card: true, videos: [video] }, 0, video, () => {}, false, undefined, undefined, t.context.currentCard);
  assert.match(t.requests[0].url, /id=128776&season=0&episode=1&voice=0&serial=false&position_ms=87000&restart=false&allow_ac3=false&tmdb=123&title=The%20Odyssey$/);
  t.requests[0].success({ ticket: 'f'.repeat(64), capture_pilot: true });
  assert.equal(t.played[0].list[0].title, 'The Odyssey');
  const [meta] = JSON.parse(t.played[0].options.tl_meta);
  assert.equal(meta.id, 'movie-123');
  assert.equal(meta.c, '123_movie');
  assert.equal(meta.r.item, 128776);
});

test('configured movie restores a voice reported by Chrome without a legacy track list', () => {
  const t = setup(false);
  t.context.openKinoAudio({ id: 128776, capture_card: true }, 0, { number: 1 }, () => {}, false, 4, undefined, t.context.currentCard);
  assert.match(t.requests[0].url, /voice=4&serial=false&position_ms=87000&restart=false&allow_ac3=false&tmdb=123$/);
});

test('Continue takes a saved LastPlay position when the local timeline is empty', () => {
  const t = setup(false);
  t.context.Lampa.Timeline.view = hash => ({ hash, time: 0 });
  t.context.get = (path, done) => {
    assert.equal(path, 'items/128776?catalog_season=0&catalog_tmdb=123&catalog_media=movie');
    done({ item: { id: 128776, capture_card: true, videos: [{ number: 1 }] } });
  };
  vm.runInContext(source.slice(source.indexOf('  window.HomeSrc ='), source.indexOf('  window.__kp_open =')), t.context);
  const resume = t.context.window.HomeSrc.kinopub.resume;
  const movie = { id: 123 };
  const checkpoint = { item: 128776, id: 'movie-123', pos: 381.458, dur: 7000 };
  const launch = (record, timeline) => {
    t.context.Lampa.Timeline.view = hash => ({ hash, ...timeline });
    resume(record, movie, 'movie', () => {}, assert.fail);
    t.requests.at(-1).success({ ticket: 'f'.repeat(64), capture_pilot: true });
    return t.played.at(-1).list[0].timeline.time;
  };
  assert.equal(launch(checkpoint, { time: 0 }), 381.458);
  assert.equal(launch(checkpoint, { time: 0, updated: 500 }), 0);
  assert.equal(launch(checkpoint, { time: 392 }), 392);
  assert.equal(launch({ ...checkpoint, done: true }, { time: 0 }), 0);
  assert.equal(launch({ ...checkpoint, id: 'movie-456' }, { time: 0 }), 0);
});

test('capture playback passes each neighboring episode its own unfinished position', () => {
  const t = setup(false);
  t.context.Lampa.Timeline.view = hash => hash === '108'
    ? { hash, time: 87, percent: 40 }
    : { hash, time: 120, percent: 100 };
  const episode = { number: 8 };
  const item = { id: 101377, seasons: [{ number: 1, episodes: [episode] }, { number: 2, episodes: [{ number: 1 }] }] };
  t.context.openKinoAudio(item, 1, episode, () => {}, false, undefined, undefined, t.context.currentCard);
  t.requests[0].success({ ticket: 'e'.repeat(64), capture_pilot: true });
  assert.deepEqual(JSON.parse(t.played[0].options.tl_meta).map(x => x.capture_resume_ms), [87000, 0]);
});

test('the child profile cannot start a server browser', () => {
  const t = setup(true);
  t.context.openKinoAudio({ id: 101377 }, 1, { number: 9, audios: tracks }, () => {});
  assert.equal(t.menu(), undefined);
  assert.equal(t.notices.length, 1);
  assert.deepEqual(t.requests, []);
});

test('card availability shares one request and retries an unknown result', () => {
  const requests = [], results = [];
  let now = 0;
  const window = { HomeUser: { owner: {} } };
  const context = { window, HomeUser: window.HomeUser, BASE: 'http://lampac',
    $: { ajax: options => requests.push(options) }, hdr: () => ({ 'X-KP-Profile': 'main' }), Date: { now: () => now } };
  vm.createContext(context);
  vm.runInContext(source.slice(source.indexOf('  var lookupCache ='), source.indexOf('  function pad2(')), context);
  const read = poll => context.lookupKp('movie', 123, (...result) => results.push(result), poll);
  read();
  read();
  assert.equal(requests.length, 1);
  requests[0].success({ pending: true });
  assert.deepEqual(results, [[0, true, undefined], [0, true, undefined]]);
  read();
  assert.equal(requests.length, 1);
  now += 15001;
  read();
  assert.equal(requests.length, 2);
  requests[1].success({ kp: 42, pending: false });
  read();
  assert.equal(requests.length, 2);
  assert.deepEqual(results.at(-1), [42, undefined, undefined]);
  now += 600001;
  read();
  requests[2].error();
  assert.deepEqual(results.at(-1), [42, true, undefined]);
  context.HomeUser.owner = {};
  read();
  assert.equal(requests.length, 4);
  requests[3].success({ pending: true, checking: true });
  assert.deepEqual(results.at(-1), [0, true, true]);
  now += 4000;
  read(true);
  assert.match(requests[4].url, /&discover=true&poll=true$/);
});

test('capture worker follows visible episode links on the expected origin and exact path', () => {
  const browser = fs.readFileSync(path.join(__dirname, '../../docker/kp-browser/chrome_capture.py'), 'utf8');
  const method = browser.slice(browser.indexOf('    def follow_link('));
  const script = /\.evaluate\(r"""([\s\S]*?)\)\("""/.exec(method)[1];
  const location = new URL('https://kino.watch/item/view/123/s3e6');
  const clicked = [];
  const document = { querySelectorAll: () => [
    'https://kino.watch/item/view/123/s3e70',
    'https://kino.watch/item/view/456/s3e7',
    'https://other.invalid/item/view/123/s3e7',
    'https://kino.watch/item/view/123/s3e7?from=playlist'
  ].map(href => Object.assign(new URL(href), { getClientRects: () => [{}], click: () => clicked.push(href) })) };
  const result = vm.runInNewContext(script + ')(["/item/view/123/s3e7"])',
    { location, document, setTimeout: fn => fn() });
  assert.equal(result, true);
  assert.deepEqual(clicked, ['https://kino.watch/item/view/123/s3e7?from=playlist']);
});

test('P0 JS: preparation abort aborts XHR, retries pass replace_attempt/replace_ticket, and 125s + start_offset_ms are wired', () => {
  const requests = [], played = [];
  let modal, aborted = 0, closedHdrs;
  const activity = {};
  const timeline = { hash: 'h1', time: 538, duration: 900, percent: 59.7 };
  function $fn(arg) {
    if (typeof arg === 'string') return { text: () => ({ 0: {}, find: () => ({}) }) };
    return { find: () => ({ 0: undefined }), text: v => ({ html: () => v }) };
  }
  $fn.extend = Object.assign;
  $fn.ajax = options => {
    const req = { abort() { aborted++; } };
    requests.push(options);
    if (options.url.includes('/kp/playback/stop')) closedHdrs = options.headers;
    return req;
  };
  let nextByte = 1;
  const context = {
    window: {
      HomeUser: { owner: { profile: { is_child: false } } },
      crypto: { getRandomValues: arr => arr.fill(nextByte++) }
    },
    Lampa: {
      Activity: { active: () => activity },
      Timeline: { view: () => timeline },
      Select: { show() {} },
      Noty: { show() {} },
      Modal: {
        render: () => null,
        open: opts => { modal = opts; },
        close() {}
      },
      Player: { callback: () => {} }
    },
    $: $fn, BASE: 'http://lampac', currentCard: { id: 123 },
    nativeHash: () => 'h1',
    splitTitle: title => ({ ru: title }),
    hdr: () => ({ 'X-KP-Profile': 'main', 'X-Home-Session': 'tok' }),
    prefs: () => ({ ac3: true }),
    startPositionPush() {}, stopPositionPush() {},
    startPlay: (list, idx, opts) => played.push({ list, idx, opts }),
    setTimeout: () => 1, clearTimeout() {}
  };
  context.HomeUser = context.window.HomeUser;
  vm.createContext(context);
  vm.runInContext(helpers, context);
  vm.runInContext(source.slice(source.indexOf('  function kinoCatalogTmdb('), source.indexOf('  window.HomeSrc.kinopub =')), context);

  const item = { id: 2277, title: 'Sintel', videos: [{ number: 1, title: 'Sintel', duration: 900 }] };
  // 1) Start and cancel via Back -> aborts startXhr and next start sends replace_attempt without replace_ticket
  context.playKinoEpisode(item, 0, item.videos[0], { index: 0 }, () => {}, false);
  assert.equal(requests.length, 1);
  assert.equal(requests[0].timeout, 125000);
  assert.match(requests[0].url, /position_ms=538000&restart=false&allow_ac3=true/);
  assert.match(requests[0].url, /expected_duration_ms=900000/);
  assert.match(requests[0].url, /attempt=(?:01){16}/);
  modal.onBack();
  assert.equal(aborted, 1);

  context.playKinoEpisode(item, 0, item.videos[0], { index: 0 }, () => {}, true);
  assert.equal(requests.length, 2);
  assert.match(requests[1].url, /position_ms=0&restart=true/);
  assert.match(requests[1].url, /replace_attempt=(?:01){16}/);
  assert.doesNotMatch(requests[1].url, /replace_ticket=/);

  const t1 = 'a'.repeat(64);
  requests[1].success({ ticket: t1, capture_pilot: true, position_ms: 0, start_offset_ms: 1500, duration_ms: 888000, voice: 0, voices: [{ id: 0, name: 'Orig' }] });
  assert.equal(played.length, 1);
  assert.equal(played[0].opts.home_capture_start_offset_ms, 1500);
  assert.equal(played[0].opts.home_start_mode, 'restart');

  // 2) Next start sends replace_ticket (not replace_attempt), and stop sends hdr()
  context.playKinoEpisode(item, 0, item.videos[0], { index: 0 }, () => {}, false);
  assert.match(requests[2].url, new RegExp(`replace_ticket=${t1}`));
  assert.doesNotMatch(requests[2].url, /replace_attempt=/);
  context.closeKinoPlayback(t1);
  assert.deepEqual(closedHdrs, { 'X-KP-Profile': 'main', 'X-Home-Session': 'tok' });
});

test('P1 JS: currentCard removed, validTmdbId rejects kp_legacy, seasons[si+1] loads without first_episode, startPlay skips interval', () => {
  assert.equal(source.includes('currentCard'), false);
  const t = setup(false);
  assert.equal(t.context.validTmdbId({ id: 123 }), '123');
  assert.equal(t.context.validTmdbId({ id: 123, kp_legacy: true }), '');
  assert.equal(t.context.validTmdbId({ id: 'kp123', source: 'kinopub' }), '');
  assert.equal(t.context.validTmdbId({ id: '1234567890123' }), '');

  // seasons[si+1] without first_episode === 1 still preloads
  const ep = { number: 8 };
  const item = { id: 42, capture_card: true, seasons: [
    { number: 2, episodes: [] },
    { number: 1, episodes: [{ number: 7 }, ep] }
  ] };
  const details = [];
  t.context.get = (path, done) => details.push({ path, done });
  t.context.openKinoAudio(item, 1, ep, () => {}, false, undefined, undefined, { id: 123 });
  assert.equal(details.length, 1);
  assert.equal(details[0].path, 'items/42?catalog_season=2&catalog_tmdb=123&catalog_media=tv');

  // startPlay skips 400ms setInterval for native KinoPub capture_pilot / AndroidJS
  let intervals = 0;
  const playCtx = {
    $: { extend: Object.assign },
    Lampa: { Player: { play() {}, playlist() {} }, Android: { openPlayer() {} } },
    setInterval: () => { intervals++; return 1; }
  };
  vm.createContext(playCtx);
  vm.runInContext(source.slice(source.indexOf('  function androidBridge('), source.indexOf('  function seasonParam(')), playCtx);
  playCtx.startPlay([{ url: 'http://x' }], 0, { home_source: 'kinopub', home_player: true, home_capture_pilot: true });
  assert.equal(intervals, 0);
  playCtx.startPlay([{ url: 'http://x' }], 0, { home_source: 'other' });
  assert.equal(intervals, 1);
});

test('P1 JS: continue.js cancelToken aborts get() XHR on timeout', () => {
  const contSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/continue.js'), 'utf8');
  let aborted = 0;
  let timeoutFn = null;
  const activity = { activity: {} };
  const ctx = {
    window: { HomeUser: { owner: { profile: { id: 'p1' } } }, HomeSrc: {} },
    Lampa: { Activity: { active: () => activity }, Noty: { show() {} } },
    API: '/kp/api/', hdr: () => ({}),
    $: { ajax: () => ({ abort() { aborted++; } }) },
    setTimeout: (fn) => { timeoutFn = fn; return 1; },
    clearTimeout: () => {},
    fallback: () => {},
    noty: () => {},
    NAMES: { kinopub: 'Кинопаб' }
  };
  ctx.window.HomeSrc.kinopub = {};
  vm.createContext(ctx);
  vm.runInContext(source.slice(source.indexOf('  function get('), source.indexOf('  function post(')), ctx);
  vm.runInContext(source.slice(source.indexOf('  function validTmdbId('), source.indexOf('  function kinoAudioTracks(')), ctx);
  vm.runInContext(source.slice(source.indexOf('  function kinoCatalogTmdb('), source.indexOf('  function withKinoSeason(')), ctx);
  vm.runInContext(source.slice(source.indexOf('  window.HomeSrc.kinopub ='), source.indexOf('  window.__kp_open =')), ctx);
  vm.runInContext(contSrc.slice(contSrc.indexOf('  function createCancelToken('), contSrc.indexOf('  // «Продолжить» запускает прежний источник')), ctx);

  ctx.run({ src: 'kinopub', item: 42, season: 1, ep: 1 }, { id: 123 }, 'tv', null);
  assert.equal(aborted, 0);
  timeoutFn();
  assert.equal(aborted, 1);
});

test('P2 JS: screenAt declared, fake watching/toggle removed, AC3/EN audio and voices_state handled', () => {
  assert.equal(source.includes('var screenAt = 0;'), true);
  assert.equal(source.includes('watching/toggle?'), false);
  assert.equal(source.includes('bookmarks/get-item-folders'), false);
  assert.equal(source.includes("device/info"), false);
  assert.equal(source.includes('озвучки уточняются при запуске'), true);

  // kinoAudioTracks respects prefs().ac3 and preserves EN tracks with ru priority
  let ac3Flag = false;
  const ctx = { prefs: () => ({ ac3: ac3Flag }) };
  vm.createContext(ctx);
  vm.runInContext(source.slice(source.indexOf('  function kinoAudioTracks('), source.indexOf('  var playbackAttempt =')), ctx);
  const sampleVideo = {
    audios: [
      { index: 1, lang: 'en', codec: 'aac', type: { title: 'Original' }, author: { title: '' } },
      { index: 2, lang: 'ru', codec: 'ac3', type: { title: 'Дубляж AC3' }, author: { title: '' } },
      { index: 3, lang: 'ru', codec: 'aac', type: { title: 'MVO' }, author: { title: 'Studio' } }
    ]
  };
  const withoutAc3 = ctx.kinoAudioTracks(sampleVideo);
  assert.deepEqual(withoutAc3.map((t) => t.index), [3, 1]);
  ac3Flag = true;
  const withAc3 = ctx.kinoAudioTracks(sampleVideo);
  assert.deepEqual(withAc3.map((t) => t.index), [2, 3, 1]);
});

test('formatSourceBadge and setBadgeText format split sources and preserve counts against KP fallback', () => {
  function mkEl() {
    const node = {
      className: '', textContent: '', children: [], parentNode: null,
      appendChild(ch) { ch.parentNode = node; node.children.push(ch); return ch; },
      insertBefore(ch, ref) { ch.parentNode = node; const i = ref ? node.children.indexOf(ref) : -1; if (i >= 0) node.children.splice(i, 0, ch); else node.children.push(ch); return ch; },
      querySelector(sel) {
        const cls = sel.slice(1);
        for (const ch of node.children) {
          if (ch.className === cls) return ch;
          const sub = ch.querySelector(sel);
          if (sub) return sub;
        }
        return null;
      },
      get firstChild() { return node.children[0] || null; }
    };
    return node;
  }
  const view = mkEl();
  const cardEl = { querySelector: (sel) => (sel === '.card__view' ? view : null) };
  const ctx = {
    document: { createElement: () => mkEl() }
  };
  vm.createContext(ctx);
  vm.runInContext(source.slice(source.indexOf('  function formatSourceBadge('), source.indexOf('  function flushHas(')), ctx);

  assert.equal(ctx.formatSourceBadge({ kp_new_kp: 2, kp_new_tor: 3, kp_new_an: 1 }), 'KP+2 TOR+3 AN+1');
  assert.equal(ctx.formatSourceBadge({ kp_new_tor: 3 }), 'TOR+3');
  assert.equal(ctx.formatSourceBadge({ kp_new_kp: 0, kp_new_tor: 0, kp_new_an: 0 }, 99), 'KP');
  assert.equal(ctx.formatSourceBadge({ kp_new_kp: 0, kp_new_tor: 0, kp_new_an: 0 }), '');

  ctx.setBadgeText(cardEl, 'TOR+3', true);
  const badgeEl = view.querySelector('.card__kp');
  assert.equal(badgeEl.textContent, 'TOR+3');
  ctx.setBadgeText(cardEl, 'KP', true);
  assert.equal(badgeEl.textContent, 'TOR+3');
  ctx.setBadgeText(cardEl, 'KP+1', true);
  assert.equal(badgeEl.textContent, 'KP+1');
});
