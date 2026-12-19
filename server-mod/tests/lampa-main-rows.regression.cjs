const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const path = require('node:path');

const kinopubSrc = fs.readFileSync(path.join(__dirname, '../HomeMedia/kinopub.js'), 'utf8');

test('promoteFireRow moves top/fire/ immediately after now_playing and wraps both with /home/cub/filter', () => {
  const start = kinopubSrc.indexOf('  function wrapCubFilter(');
  const end = kinopubSrc.indexOf('  // Долгое удержание:', start);
  assert.ok(start > 0 && end > start);
  const ajaxCalls = [];
  const nowPlaying = function (cb) { return cb({ url: '/movie/now_playing', title: 'Сейчас смотрят', icon_svg: '<svg/>', results: [{ id: 1 }, { id: 2 }] }); };
  const other = function (cb) { return cb({ url: '/other', results: [{ id: 3 }] }); };
  const fire = function (cb) { return cb({ url: 'top/fire/movie', title: 'Огонь', results: [{ id: 4 }, { id: 5 }] }); };
  const ctx = {
    BASE: 'http://server:9118',
    hdr: () => ({ 'X-KP-Profile': 'p1' }),
    $: {
      ajax: opts => {
        ajaxCalls.push(opts);
        const parsed = JSON.parse(opts.data);
        if (parsed.results[0].id === 1) opts.success({ results: [{ id: 1, release_quality: '4K' }] });
        else opts.error();
      }
    },
    Lampa: {
      ContentRows: {
        call: function (screen, params, calls) {
          calls.push(nowPlaying, other, other, fire);
        }
      }
    }
  };
  vm.createContext(ctx);
  vm.runInContext(kinopubSrc.slice(start, end) + '\npromoteFireRow();', ctx);
  const calls = [];
  ctx.Lampa.ContentRows.call('main', {}, calls);
  assert.equal(calls.length, 4);
  assert.equal(calls[0].__home_avail_wrapped, true);
  assert.equal(calls[1].__home_avail_wrapped, true);
  assert.equal(calls[2], other);

  let nowOut, fireOut, emptyOut;
  calls[0](j => { nowOut = j; });
  assert.equal(nowOut.title, 'Сейчас смотрят');
  assert.equal(nowOut.icon_svg, '<svg/>');
  assert.equal(nowOut.results.length, 1);
  assert.equal(nowOut.results[0].release_quality, '4K');
  assert.equal(ajaxCalls[0].url, 'http://server:9118/home/cub/filter');
  assert.equal(ajaxCalls[0].type, 'POST');

  // graceful fallback on error preserves original results
  calls[1](j => { fireOut = j; });
  assert.equal(fireOut.title, 'Огонь');
  assert.equal(fireOut.results.length, 2);

  // empty results skip POST
  const emptyWrap = ctx.wrapCubFilter(cb => cb({ results: [] }), 'movie');
  const before = ajaxCalls.length;
  emptyWrap(j => { emptyOut = j; });
  assert.equal(ajaxCalls.length, before);
  assert.equal(emptyOut.results.length, 0);
});

test('kinopub row order keeps continue at 0 and moves remaining rows to >= 9', () => {
  const start = kinopubSrc.indexOf('    var rowDefs = [');
  const end = kinopubSrc.indexOf('    window.__kp_rows_registered = true;', start);
  assert.ok(start > 0 && end > start);
  const added = [];
  const ctx = {
    window: {
      HomeUser: {
        owner: {
          profile: {
            rows: {
              history: { enabled: true, order: 0 },
              continue: { enabled: true, order: 1 },
              new_movie: { enabled: false, order: 2 }
            }
          }
        }
      }
    },
    addRow: (name, title, mode, idx) => added.push({ name, mode, idx })
  };
  ctx.HomeUser = ctx.window.HomeUser;
  vm.createContext(ctx);
  vm.runInContext(kinopubSrc.slice(start, end), ctx);
  const cont = added.find(r => r.mode === 'continue');
  const hist = added.find(r => r.mode === 'history');
  assert.equal(cont.idx, 0);
  assert.equal(hist.idx, 9);
  assert.equal(added.some(r => r.mode === 'new_movie'), false);
  assert.ok(added.filter(r => r.mode !== 'continue').every(r => Number.isInteger(r.idx) && r.idx >= 9));
});

test('fetchItems appends strip only when opts.strip is provided', () => {
  const start = kinopubSrc.indexOf('  function fetchItems(');
  const end = kinopubSrc.indexOf('  // Штатное открытие страницы карточки Lampa', start);
  assert.ok(start > 0 && end > start);
  const calls = [];
  const ctx = {
    BASE: 'http://server:9118',
    hdr: () => ({}),
    window: {},
    $: { ajax: opts => calls.push(opts) }
  };
  vm.createContext(ctx);
  vm.runInContext(kinopubSrc.slice(start, end), ctx);
  ctx.fetchItems('new_movie', 1, () => {}, () => {}, null, { strip: 24, timeout: 22000 });
  ctx.fetchItems('new_movie', 2, () => {}, () => {});
  assert.match(calls[0].url, /&strip=24/);
  assert.equal(calls[0].timeout, 22000);
  assert.doesNotMatch(calls[1].url, /strip=/);
  assert.equal(calls[1].timeout, 35000);
});

test('kinopub badge scanner skips offscreen cards and unmarks failed batch for retry after cooldown', () => {
  assert.match(kinopubSrc, /if \(!kpVisible\(el\)\) continue;/);
  assert.match(kinopubSrc, /timeout: 15000/);
  assert.match(kinopubSrc, /el\.removeAttribute\('data-kp-scanned'\)/);
  assert.match(kinopubSrc, /hasInflight/);
});
