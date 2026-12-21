(function () {
  'use strict';
  if (window.__home_teamplay_enabled !== true || window.plugin_home_teamplay_ready) return;
  window.plugin_home_teamplay_ready = true;

  var BASE = '{localhost}'.replace(/\/$/, '');
  if (!BASE || BASE.indexOf('{') === 0) BASE = location.origin;
  var CSS = '.card__kstack{position:absolute;top:.45em;right:.45em;z-index:3;display:flex;flex-direction:row;flex-wrap:wrap;justify-content:flex-end;align-items:flex-start;max-width:calc(100% - .9em)}'
    + '.card__kstack>*+*{margin-left:.22em}'
    + '.card__tt{background:#0b84f3;color:#fff;font-weight:700;font-size:.72em;line-height:1.15;padding:.22em .45em;border-radius:.3em;box-shadow:0 0 .3em rgba(0,0,0,.5);white-space:nowrap}';
  try {
    var st = document.createElement('style');
    st.textContent = CSS;
    document.head.appendChild(st);
  } catch (e) {}

  function getMaxH() {
    try { return parseInt(localStorage.getItem('home_maxh_v1') || '0', 10) || 0; } catch (e) { return 0; }
  }
  function cardMedia(c) {
    if (!c) return 'movie';
    if (c.media_type === 'tv' || c.media_type === 'movie') return c.media_type;
    return (c.name || c.original_name || c.first_air_date || c.number_of_seasons) ? 'tv' : 'movie';
  }
  function postJson(path, body, ok, fail) {
    $.ajax({
      url: BASE + path, type: 'POST', contentType: 'application/json; charset=utf-8',
      dataType: 'json', cache: false, timeout: 20000, data: JSON.stringify(body || {}),
      success: ok, error: fail
    });
  }

  var hbTimer = null;
  function stopHb() { if (hbTimer) { clearInterval(hbTimer); hbTimer = null; } }
  function startHb() {
    stopHb();
    hbTimer = setInterval(function () {
      postJson('/home/tp/heartbeat', {}, function () {}, function () {});
    }, 90000);
  }

  function playAsset(card, season, episode, startSec, onOk, onFail, token) {
    if (token && typeof token.isActive === 'function' && !token.isActive()) return;
    var media = cardMedia(card);
    Lampa.Noty.show('TV.TEAM: получаю поток…');
    postJson('/home/tp/play', {
      media: media, tmdb: parseInt(card.id, 10) || 0,
      season: season || 0, episode: episode || 0,
      max_height: getMaxH()
    }, function (d) {
      if (token && typeof token.isActive === 'function' && !token.isActive()) {
        postJson('/home/tp/stop', {}, function () {}, function () {});
        return;
      }
      if (!d || !d.ok || !d.url) {
        Lampa.Noty.show('TV.TEAM: поток недоступен');
        if (typeof onFail === 'function') onFail('поток недоступен');
        return;
      }
      startHb();
      var title = d.title || card.title || card.name || 'TV.TEAM';
      if (media === 'tv' && season > 0 && episode > 0) title += ' · S' + season + 'E' + episode;
      var payload = {
        url: d.url, title: title, card: card, quality: d.label ? { } : undefined,
        hs: { src: 'teamplay', season: media === 'tv' ? (season || 0) : undefined, ep: media === 'tv' ? (episode || 0) : undefined, q: d.label || undefined },
        timeline: { hash: Lampa.Utils.hash(media + ':' + card.id + ':' + (season || 0) + ':' + (episode || 0)) }
      };
      if (startSec > 0) payload.timeline.time = startSec;
      Lampa.Player.play(payload);
      Lampa.Player.callback(function () {
        stopHb();
        postJson('/home/tp/stop', {}, function () {}, function () {});
      });
      if (typeof onOk === 'function') onOk();
    }, function (xhr) {
      if (token && typeof token.isActive === 'function' && !token.isActive()) return;
      var err = xhr && xhr.responseJSON && xhr.responseJSON.error;
      var msg = 'ошибка запуска';
      if (err === 'only_4k') msg = 'доступно только в 4K';
      else if (err === 'tp_slots_busy') msg = 'все слоты заняты';
      else if (err === 'not_found') msg = 'нет в каталоге';
      Lampa.Noty.show('TV.TEAM: ' + msg);
      if (typeof onFail === 'function') onFail(msg);
    });
  }

  function openCard(card) {
    var media = cardMedia(card);
    $.ajax({
      url: BASE + '/home/tp/item?media=' + media + '&tmdb=' + card.id + '&max_height=' + getMaxH(),
      dataType: 'json', cache: false, timeout: 15000,
      success: function (d) {
        if (!d || !d.ok) { Lampa.Noty.show('TV.TEAM: нет в каталоге'); return; }
        if (window.HomeTpMark) window.HomeTpMark(media + ':' + card.id, true, 0);
        if (media === 'movie') { playAsset(card, 0, 0, 0); return; }
        var seasons = d.seasons || [];
        if (!seasons.length) { Lampa.Noty.show('TV.TEAM: серии не найдены'); return; }
        var items = seasons.map(function (s) {
          var sn = s.season || s.s || 1;
          return { title: 'Сезон ' + sn, s: sn, episodes: s.episodes || [] };
        });
        Lampa.Select.show({
          title: 'TV.TEAM · Выберите сезон', items: items,
          onSelect: function (a) {
            var eps = (a.episodes || []).map(function (ep) {
              var en = ep.episode || ep.e || 1;
              return { title: en + '. ' + (ep.title || ('Серия ' + en)), e: en };
            });
            Lampa.Select.show({
              title: 'TV.TEAM · Сезон ' + a.s, items: eps,
              onSelect: function (eItem) { playAsset(card, a.s, eItem.e, 0); },
              onBack: function () { Lampa.Controller.toggle('full_start'); }
            });
          },
          onBack: function () { Lampa.Controller.toggle('full_start'); }
        });
      },
      error: function (xhr) {
        var err = xhr && xhr.responseJSON && xhr.responseJSON.error;
        if (err === 'only_4k') Lampa.Noty.show('TV.TEAM: доступно только в 4K');
        else Lampa.Noty.show('TV.TEAM: нет в каталоге');
      }
    });
  }

  window.HomeSrc = window.HomeSrc || {};
  window.HomeSrc.teamplay = {
    resume: function (rec, movie, media, ok, fail, token) {
      // Legacy fallback: resume(card, s, e, sec)
      if (typeof ok === 'number' || (rec && rec.id && !movie)) {
        playAsset(rec, movie || 0, media || 0, ok || 0);
        return;
      }
      var card = movie || {};
      var tgt = (rec && rec.nxt) ? rec.nxt : rec;
      var s = tgt && tgt.season != null ? (parseInt(tgt.season, 10) || 0) : 0;
      var e = tgt && tgt.ep != null ? (parseInt(tgt.ep, 10) || 0) : 0;
      var isTv = (media === 'tv') || (card.media_type === 'tv') || (s > 0 || e > 0);
      if (rec && rec.done && !rec.nxt && isTv && e > 0) e = e + 1;
      var sec = (rec && !rec.done && !rec.nxt && rec.pos > 0) ? (parseInt(rec.pos, 10) || 0) : 0;
      playAsset(card, s, e, sec, ok, fail, token);
    },
    open: function (card) { openCard(card); }
  };

  // Кнопка TV.TEAM на странице карточки
  Lampa.Listener.follow('full', function (e) {
    if (e.type !== 'complite' || !e.data || !e.data.movie) return;
    var card = e.data.movie;
    var render = e.object && e.object.activity && e.object.activity.render ? e.object.activity.render() : null;
    if (!render || render.find('.view--teamplay').length) return;
    var icon = '<svg viewBox="0 0 24 24" width="24" height="24" fill="none" aria-hidden="true">'
      + '<rect x="2.5" y="4" width="19" height="14" rx="2.5" stroke="currentColor" stroke-width="1.8"/>'
      + '<path d="M8 21h8M12 18v3" stroke="currentColor" stroke-width="1.8" stroke-linecap="round"/>'
      + '<path d="m10 8.5 5.5 2.75L10 14V8.5Z" fill="currentColor"/></svg>';
    var btn = $('<div class="full-start__button selector view--teamplay" data-subtitle="TV.TEAM">' + icon + '<span>TV.TEAM</span></div>');
    btn.on('hover:enter', function () { openCard(card); });
    var anchor = render.find('.view--lift, .view--kinopub, .view--torrent').last();
    if (anchor.length) anchor.after(btn);
    else render.find('.buttons--container, .full-start__buttons, .full-start-new__buttons').first().append(btn);
    try { Lampa.Controller.collectionAppend(btn); } catch (err) {}
  });

  // Бейджи TT / TT+N на карточках
  var ttCache = {};
  var ttQueue = {};
  var ttTimer = null;
  function ensureTtStack(view) {
    var s = view.querySelector('.card__kstack');
    if (s) return s;
    s = document.createElement('div');
    s.className = 'card__kstack';
    view.appendChild(s);
    return s;
  }
  function ttBadge(el, n) {
    if (!el || !el.querySelector) return;
    var view = el.querySelector('.card__view');
    if (!view) return;
    var stack = ensureTtStack(view);
    var old = stack.querySelector('.card__tt') || view.querySelector('.card__tt');
    var text = n > 0 ? ('TT+' + n) : 'TT';
    if (old) {
      if (old.textContent !== text) old.textContent = text;
      if (old.parentNode !== stack) stack.appendChild(old);
      return;
    }
    var b = document.createElement('div');
    b.className = 'card__tt';
    b.textContent = text;
    stack.appendChild(b);
  }
  function ttVisible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0 &&
      r.bottom >= -120 && r.top <= (window.innerHeight || 1080) + 120 &&
      r.right >= -120 && r.left <= (window.innerWidth || 1920) + 120;
  }
  function flushTt() {
    ttTimer = null;
    var keys = Object.keys(ttQueue);
    if (!keys.length) return;
    var batch = keys.slice(0, 60);
    var items = [];
    batch.forEach(function (k) {
      var meta = ttQueue[k];
      delete ttQueue[k];
      if (meta && meta.id) items.push(meta);
    });
    if (!items.length) return;
    var reqAt = Date.now();
    postJson('/home/tp/has', { max_height: getMaxH(), items: items }, function (d) {
      if (!d) return;
      batch.forEach(function (k) {
        if (ttCache[k] && ttCache[k].at > reqAt) return;
        var row = d[k];
        ttCache[k] = { at: Date.now(), has: !!(row && row.has), n: (row && row.new) || 0 };
      });
      paintVisible();
    }, function () {});
    if (Object.keys(ttQueue).length) ttTimer = setTimeout(flushTt, 400);
  }
  function cardYear(cd) {
    var s = String((cd && (cd.release_date || cd.first_air_date)) || '');
    var y = parseInt(s.slice(0, 4), 10);
    return (y >= 1900 && y <= 2100) ? y : 0;
  }
  function paintVisible() {
    var nodes = document.querySelectorAll('.card');
    var now = Date.now();
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i], cd = el.card_data;
      if (!cd || !cd.id || !(parseInt(cd.id, 10) > 0)) continue;
      if (!ttVisible(el)) continue;
      var m = cardMedia(cd);
      var id = parseInt(cd.id, 10);
      var k = m + ':' + id;
      if (cd.tt_has === true) {
        ttBadge(el, parseInt(cd.kp_new_tt, 10) || 0);
        continue;
      }
      if (cd.tt_has === false) continue;
      var c = ttCache[k];
      var ttl = c && c.has ? 6 * 3600000 : 120000;
      if (c && now - c.at < ttl) {
        if (c.has) ttBadge(el, c.n);
      } else if (!ttQueue[k]) {
        ttQueue[k] = {
          m: m, id: id,
          t: String(cd.title || cd.name || '').slice(0, 120),
          o: String(cd.original_title || cd.original_name || '').slice(0, 120),
          y: cardYear(cd)
        };
      }
    }
    if (!ttTimer && Object.keys(ttQueue).length) ttTimer = setTimeout(flushTt, 250);
  }
  window.HomeTpMark = function (key, has, n) {
    if (!key) return;
    ttCache[key] = { at: Date.now(), has: !!has, n: n || 0 };
    var nodes = document.querySelectorAll('.card');
    for (var i = 0; i < nodes.length; i++) {
      var el = nodes[i], cd = el.card_data;
      if (!cd || !cd.id) continue;
      if ((cardMedia(cd) + ':' + parseInt(cd.id, 10)) === key) {
        cd.tt_has = !!has;
        if (has) ttBadge(el, n || 0);
        else { var oldTt = el.querySelector && el.querySelector('.card__tt'); if (oldTt && oldTt.parentNode) oldTt.parentNode.removeChild(oldTt); }
      }
    }
  };
  if (window.__home_dom_bus && typeof window.__home_dom_bus.on === 'function') {
    window.__home_dom_bus.on(paintVisible);
  } else {
    var ttMoTimer = null;
    if (typeof MutationObserver !== 'undefined' && document.body) {
      new MutationObserver(function () { if (!ttMoTimer) ttMoTimer = setTimeout(function () { ttMoTimer = null; paintVisible(); }, 350); })
        .observe(document.body, { childList: true, subtree: true });
    }
    setInterval(paintVisible, 1200);
  }
  paintVisible();
})();
