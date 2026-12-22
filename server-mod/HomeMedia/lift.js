(function () {
  'use strict';
  if (window.__home_lift_ready) return; window.__home_lift_ready = true;
  var BASE = '{localhost}', manager = { generation: 0, requests: [] }, active = null;
  if (BASE.indexOf('{') === 0) BASE = location.origin;

  function owner() { return window.HomeUser && HomeUser.owner; }
  function current() { return Lampa.Activity.active(); }
  function note(s) { Lampa.Noty.show(s); }
  function cancel() { if (active) active.attempt.cancel(); active = null; }
  function maxHeightPref() {
    try { return parseInt(localStorage.getItem('home_maxh_v1') || '0', 10) || 0; } catch (e) { return 0; }
  }
  function liftDirectId(card) {
    var s = String(card && card.id || '');
    return s.indexOf('lf_') === 0 ? (parseInt(s.slice(3), 10) || 0) : 0;
  }
  function cardKeyOf(card, media) {
    var lid = liftDirectId(card);
    return lid > 0 ? ('lf' + lid + '_' + media) : (String(card.id) + '_' + media);
  }
  function identityOf(card, media, s, e) {
    var lid = liftDirectId(card);
    var prefix = lid > 0 ? ('lf' + lid) : String(card.id);
    return media === 'movie' ? ('movie-' + prefix) : ('tv-' + prefix + '-s' + s + 'e' + e);
  }

  function request(c, path, body, ok) {
    if (!c.attempt.valid()) return;
    var xhr = $.ajax({
      url: BASE + path, type: body ? 'POST' : 'GET', data: body ? JSON.stringify(body) : undefined,
      contentType: body ? 'application/json' : undefined, dataType: 'json', timeout: 45000, cache: false,
      success: function (r) { if (c.attempt.valid()) ok(r); },
      error: function (x) {
        if (!c.attempt.valid()) return;
        var code = x.responseJSON && x.responseJSON.error;
        var msg = (code === 'lift_1080_unavailable' || code === 'no_stream_matching_quality')
          ? 'Lift: нет видео в качестве 1080p+'
          : (code || 'Lift не отвечает');
        finish(c, false, msg);
      }
    });
    manager.requests.push(xhr);
  }

  function finish(c, ok, message) {
    if (!c.attempt.valid() || c.settled) return; c.settled = true;
    if (ok) { if (c.ok) c.ok(); }
    else { c.attempt.cancel(); if (active === c) active = null; if (c.fail) c.fail(message); else note(message); }
  }

  function choose(c, title, items, select, onBack, onLong) {
    if (!c.attempt.valid()) return;
    if (!items.length) return finish(c, false, 'В Lift нет подходящего варианта');
    Lampa.Select.show({
      title: title, items: items, home_episodes: !!onLong,
      onSelect: function (it) { if (c.attempt.valid()) select(it); },
      onLong: onLong,
      onBack: function () {
        if (!c.attempt.valid()) return;
        if (onBack) onBack();
        else { cancel(); Lampa.Controller.toggle(c.previous); }
      }
    });
  }

  function bindTitle(c, candidates, onDone) {
    var list = (candidates || []).map(function (x) {
      return { title: (x.name || '') + ' (' + (x.year || '?') + ')', subtitle: x.origin_name || '', candidate: x };
    });
    list.push({ title: 'Найти вручную по названию…', manual: true });
    function pick(items) {
      choose(c, 'Lift · Выберите соответствие', items, function (choice) {
        if (choice.manual) {
          var q = c.card.title || c.card.name || c.card.original_title || c.card.original_name || '';
          request(c, '/home/lift/find', { query: q }, function (res) {
            var found = (res.items || []).map(function (x) {
              return { title: (x.name || '') + ' (' + (x.year || '?') + ')', subtitle: x.origin_name || '', candidate: x };
            });
            pick(found);
          });
          return;
        }
        request(c, '/home/lift/bind-title', { media: c.media, tmdb: c.card.id, item: choice.candidate.id }, function () {
          if (onDone) onDone();
        });
      });
    }
    pick(list);
  }

  function launch(c, target, preferredVoice) {
    var lid = liftDirectId(c.card);
    var vp9Hw = (window.AndroidJS && typeof AndroidJS.supportsHardwareVp9 === 'function') ? !!AndroidJS.supportsHardwareVp9() : true;
    var body = { media: c.media, tmdb: lid > 0 ? 0 : c.card.id, item: lid > 0 ? lid : 0, season: target.season, episode: target.episode, max_height: maxHeightPref(), vp9_hw: vp9Hw };
    if (preferredVoice) body.voice_name = preferredVoice;
    request(c, '/home/lift/resolve', body, function (r) {
      if (!c.attempt.valid()) return;
      var context = {
        profileId: c.owner.profile.id,
        identity: identityOf(c.card, c.media, target.season, target.episode),
        cardKey: cardKeyOf(c.card, c.media),
        card: c.card, base: BASE, season: target.season, episode: target.episode
      };
      var data;
      try { data = LiftFlow.packet(context, r, r.selected_voice); }
      catch (e) { return finish(c, false, 'Lift: неверные данные запуска'); }
      data.lift_launch_id = manager.generation;
      try { Lampa.Player.play(data); }
      catch (e) { finish(c, false, 'Lift: не удалось передать запуск'); }
    });
  }

  function showEpisodes(c, d, seasonObj) {
    var items = (seasonObj.episodes || []).map(function (ep) {
      var mark = ep.watched ? '✓ ' : (ep.time > 0 ? '▶ ' : '');
      var sub = ep.watched ? 'просмотрено' : (ep.time > 0 ? 'остановлено на ' + Math.floor(ep.time / 60) + ':' + ('0' + Math.floor(ep.time % 60)).slice(-2) : '');
      return {
        title: mark + (ep.episode + '. ' + (ep.title || ('Серия ' + ep.episode))),
        subtitle: sub,
        ep: ep,
        selected: false
      };
    });
    var firstUnwatched = items.findIndex(function (x) { return !x.ep.watched; });
    if (firstUnwatched >= 0) items[firstUnwatched].selected = true;
    var singleSeason = (d.seasons || []).length === 1;
    if (singleSeason && liftDirectId(c.card) > 0) {
      items.push({
        title: d.in_my ? '✓ В «Моих сериалах» (убрать)' : '☆ Добавить в «Мои сериалы»',
        toggleMy: true
      });
    }
    choose(c, seasonObj.title || ('Сезон ' + seasonObj.season), items, function (it) {
      if (it.toggleMy) {
        var lid = liftDirectId(c.card);
        request(c, '/kp/watchlist/toggle?type=tv&item=' + lid + '&on=' + (d.in_my ? '0' : '1'), null, function (r) {
          d.in_my = !!(r && r.on);
          note(d.in_my ? 'Добавлено в «Мои сериалы»' : 'Убрано из «Моих сериалов»');
          showEpisodes(c, d, seasonObj);
        });
        return;
      }
      launch(c, { season: it.ep.season, episode: it.ep.episode }, d.last_voice);
    }, singleSeason ? null : function () {
      showSeasons(c, d);
    }, function (it, itemEl) {
      if (!it || !it.ep || !window.HomeEpisodeMark) return;
      var nextWatched = !it.ep.watched;
      window.HomeEpisodeMark({
        id: identityOf(c.card, 'tv', it.ep.season, it.ep.episode),
        hash: it.ep.hash, card: cardKeyOf(c.card, 'tv'), watched: nextWatched
      }, function () {
        it.ep.watched = nextWatched;
        if (nextWatched) it.ep.time = 0;
        it.title = (nextWatched ? '✓ ' : '') + it.ep.episode + '. ' + (it.ep.title || ('Серия ' + it.ep.episode));
        it.subtitle = nextWatched ? 'просмотрено' : '';
        if (itemEl) {
          var t = itemEl.querySelector('.selectbox-item__title');
          var s = itemEl.querySelector('.selectbox-item__subtitle');
          if (t) t.textContent = it.title;
          if (s) s.textContent = it.subtitle;
        }
      });
    });
  }

  function showSeasons(c, d) {
    var seasons = d.seasons || [];
    if (seasons.length === 1) return showEpisodes(c, d, seasons[0]);
    var items = seasons.map(function (s) {
      var done = s.watched_count >= s.total_count && s.total_count > 0;
      var started = !done && s.watched_count > 0;
      return {
        title: (done ? '✓ ' : (started ? '▶ ' : '')) + s.title,
        subtitle: 'просмотрено ' + s.watched_count + ' из ' + s.total_count,
        seasonObj: s,
        selected: !done
      };
    });
    var admin = c.owner.profile.is_admin && !c.owner.profile.is_child;
    if (liftDirectId(c.card) > 0) {
      var inMy = !!d.in_my;
      items.push({
        title: inMy ? '✓ В «Моих сериалах» (убрать)' : '☆ Добавить в «Мои сериалы»',
        toggleMy: true
      });
    }
    if (admin && liftDirectId(c.card) === 0) items.push({ title: 'Сменить сопоставление Lift…', rebind: true });
    choose(c, 'Lift · Сезоны', items, function (it) {
      if (it.toggleMy) {
        var lid = liftDirectId(c.card);
        request(c, '/kp/watchlist/toggle?type=tv&item=' + lid + '&on=' + (d.in_my ? '0' : '1'), null, function (r) {
          d.in_my = !!(r && r.on);
          note(d.in_my ? 'Добавлено в «Мои сериалы»' : 'Убрано из «Моих сериалов»');
          showSeasons(c, d);
        });
        return;
      }
      if (it.rebind) return bindTitle(c, d.candidates, function () { open(c.card, c.media, null, c.ok, c.fail); });
      showEpisodes(c, d, it.seasonObj);
    });
  }

  function open(card, media, rec, ok, fail) {
    cancel();
    if (!window.__home_lift_enabled) return fail ? fail('Источник Lift выключен') : note('Источник Lift выключен');
    if (!window.AndroidJS || typeof AndroidJS.liftVersion !== 'function' || AndroidJS.liftVersion() < 1)
      return fail ? fail('Обновите APK для Lift') : note('Обновите APK для Lift');
    var c = {
      card: card, media: media, owner: JSON.parse(JSON.stringify(owner())), ok: ok, fail: fail, settled: false,
      previous: (Lampa.Controller.enabled() || {}).name || 'full_start'
    };
    c.attempt = LiftFlow.attempt(manager, owner, current); active = c;

    var mh = maxHeightPref();
    var lid = liftDirectId(card);
    var idParam = lid > 0 ? '&item=' + lid : '&tmdb=' + encodeURIComponent(card.id);
    request(c, '/home/lift/item?media=' + encodeURIComponent(media) + idParam + (mh > 0 ? '&max_height=' + mh : ''), null, function (d) {
      var admin = c.owner.profile.is_admin && !c.owner.profile.is_child;
      if (d.reason === 'no_stream_matching_quality') {
        return finish(c, false, 'Lift: нет видео в качестве 1080p+');
      }
      if (!d.matched) {
        if (!admin) return finish(c, false, 'Lift: видео не найдено');
        return bindTitle(c, d.candidates, function () { open(card, media, rec, ok, fail); });
      }
      if (media === 'movie') {
        return launch(c, { season: 0, episode: 0 }, (rec && rec.voice_name) || d.last_voice);
      }
      if (rec && !rec.done) {
        return launch(c, { season: Number(rec.season), episode: Number(rec.ep) }, rec.voice_name || d.last_voice);
      }
      if (rec && rec.done) {
        var flat = [];
        (d.seasons || []).forEach(function (s) {
          (s.episodes || []).forEach(function (e) { flat.push({ season: e.season, episode: e.episode }); });
        });
        var idx = flat.findIndex(function (x) { return x.season === Number(rec.season) && x.episode === Number(rec.ep); });
        if (idx >= 0 && idx + 1 < flat.length)
          return launch(c, flat[idx + 1], rec.voice_name || d.last_voice);
        return finish(c, false, 'Lift: следующей серии нет');
      }
      showSeasons(c, d);
    });
  }

  window.__lift_open = open;
  window.HomeLift = {
    open: open,
    cancel: cancel,
    track: function (xhr) { manager.requests.push(xhr); },
    valid: function (data) { return !!(active && data && data.lift_launch_id === manager.generation && active.attempt.valid()); },
    accepted: function (data) { if (this.valid(data)) finish(active, true); },
    failed: function (data, message) { if (this.valid(data)) finish(active, false, message); }
  };
  window.HomeSrc = window.HomeSrc || {};
  HomeSrc.lift = {
    resume: function (rec, card, media, ok, fail, token) {
      if (token && token.onCancel) token.onCancel(cancel);
      open(card, media, rec, ok, fail);
    },
    cancel: cancel
  };

  function icon() {
    return '<svg viewBox="0 0 24 24" width="24" height="24" fill="none" aria-hidden="true"><rect x="3" y="4" width="18" height="16" rx="3" stroke="currentColor" stroke-width="1.7"/><path d="m10 8 6 4-6 4Z" fill="currentColor"/></svg>';
  }

  function addButton(card, media, render) {
    if (!window.__home_lift_enabled || !card || !render || typeof render.find !== 'function') return;
    if (typeof media !== 'string' || !/^(movie|tv)$/.test(media))
      media = card.media_type || ((card.name || card.original_name) ? 'tv' : 'movie');
    if (!/^(movie|tv)$/.test(media) || !/^(lf_)?\d+$/.test(String(card.id)) || card.source === 'wrestling' || render.find('.view--lift').length) return;
    var button = $('<div class="full-start__button selector view--lift">' + icon() + '<span>Lift</span></div>');
    button.on('hover:enter', function () { open(card, media, null); });
    var anchor = render.find('.view--torrent, .view--kinopub').first();
    if (anchor.length) anchor.after(button);
    else render.find('.buttons--container, .full-start__buttons, .full-start-new__buttons').first().append(button);
    try { if (button.is(':visible')) Lampa.Controller.collectionAppend(button); } catch (ignore) { }
  }

  var lfHasCache = {}, lfHasQueue = {}, lfHasRetries = {}, lfHasTimer = null;
  function ensureLfStack(view) {
    var s = view.querySelector('.card__kstack');
    if (s) return s;
    s = document.createElement('div');
    s.className = 'card__kstack';
    view.appendChild(s);
    return s;
  }
  function lfBadge(el, n) {
    if (typeof document === 'undefined' || !el || !el.querySelector) return;
    var view = el.querySelector('.card__view');
    if (!view) return;
    var stack = ensureLfStack(view);
    var kpb = stack.querySelector('.card__kp');
    var old = stack.querySelector('.card__lf') || view.querySelector('.card__lf');
    if (kpb && kpb.textContent.indexOf('+') >= 0) {
      if (old) old.remove();
      return;
    }
    var txt = n > 0 ? 'LF+' + n : 'LF';
    if (old) {
      if (old.textContent !== txt) old.textContent = txt;
      if (old.parentNode !== stack) stack.appendChild(old);
      return;
    }
    var b = document.createElement('div');
    b.className = 'card__lf';
    b.textContent = txt;
    stack.appendChild(b);
  }
  var lfHasInflight = false, lfHasFailAt = {};
  function lfVisible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0 &&
      r.bottom >= -120 && r.top <= (window.innerHeight || 1080) + 120 &&
      r.right >= -120 && r.left <= (window.innerWidth || 1920) + 120;
  }
  function lfScanPaused() {
    return (typeof document !== 'undefined' && document.hidden) ||
      !!(window.Lampa && Lampa.Player && Lampa.Player.opened && Lampa.Player.opened());
  }
  function flushLfHas() {
    lfHasTimer = null;
    if (lfHasInflight) return;
    var keys = Object.keys(lfHasQueue).slice(0, 40);
    if (!keys.length) return;
    var batch = {}; keys.forEach(function (k) { batch[k] = lfHasQueue[k]; delete lfHasQueue[k]; });
    lfHasInflight = true;
    $.ajax({
      url: BASE + '/home/lift/has?keys=' + encodeURIComponent(keys.join(',')), dataType: 'json', timeout: 15000, cache: false,
      success: function (d) {
        keys.forEach(function (k) {
          delete lfHasFailAt[k];
          var v = d && d[k];
          if (v === null || v === undefined) {
            lfHasRetries[k] = (lfHasRetries[k] || 0) + 1;
            if (lfHasRetries[k] <= 2) setTimeout(function () {
              (lfHasQueue[k] = lfHasQueue[k] || []).push.apply(lfHasQueue[k], batch[k] || []);
              if (!lfHasTimer && !lfHasInflight) lfHasTimer = setTimeout(flushLfHas, 300);
            }, 7000);
            return;
          }
          if (!v.has) {
            lfHasCache[k] = { has: false, n: 0, t: Date.now() };
            return;
          }
          lfHasCache[k] = { has: true, n: v.new || 0, t: Date.now() };
          (batch[k] || []).forEach(function (el) { lfBadge(el, v.new || 0); });
        });
      },
      error: function () {
        var now = Date.now();
        keys.forEach(function (k) {
          lfHasFailAt[k] = now;
          (batch[k] || []).forEach(function (el) {
            try { if (el && el.removeAttribute) el.removeAttribute('data-lf-scanned'); } catch (e) {}
          });
        });
      },
      complete: function () {
        lfHasInflight = false;
        if (Object.keys(lfHasQueue).length && !lfHasTimer) lfHasTimer = setTimeout(flushLfHas, 300);
      }
    });
  }
  function scanLfCards() {
    if (!window.__home_lift_enabled || typeof document === 'undefined' || lfScanPaused()) return;
    var now = Date.now();
    var cards = document.querySelectorAll('.card:not([data-lf-scanned])');
    for (var i = 0; i < cards.length; i++) {
      var el = cards[i], d = el.card_data;
      if (!d) continue;
      if (!lfVisible(el)) continue;
      var id = parseInt(d.id, 10);
      var key = (id && String(d.id) === String(id) && d.source !== 'wrestling')
        ? ((d.name || d.original_name ? 'tv' : 'movie') + ':' + id) : '';
      if (key && lfHasFailAt[key] && (now - lfHasFailAt[key] < 60000)) continue;
      el.setAttribute('data-lf-scanned', '1');
      if (d.lf_has) { lfBadge(el, d.kp_new_lf || d.lf_new || 0); continue; }
      if (!key) continue;
      if (lfHasCache[key] && Date.now() - lfHasCache[key].t < 6 * 3600 * 1000) {
        if (lfHasCache[key].has) lfBadge(el, lfHasCache[key].n);
        continue;
      }
      (lfHasQueue[key] = lfHasQueue[key] || []).push(el);
    }
    if (Object.keys(lfHasQueue).length && !lfHasTimer && !lfHasInflight) lfHasTimer = setTimeout(flushLfHas, 400);
  }
  function hookLfBadges() {
    if (typeof document === 'undefined' || !document.head || !document.body) return;
    var st = document.createElement('style');
    st.textContent = '.card__kstack{position:absolute;top:.45em;right:.45em;z-index:3;display:flex;flex-direction:row;flex-wrap:wrap;justify-content:flex-end;align-items:flex-start;gap:.22em;max-width:calc(100% - .9em)}' +
      '.card__lf{background:#2ecc71;color:#062012;font-weight:700;font-size:.72em;line-height:1.15;padding:.22em .45em;border-radius:.3em;box-shadow:0 0 .3em rgba(0,0,0,.5);white-space:nowrap}';
    document.head.appendChild(st);
    if (window.__home_dom_bus && typeof window.__home_dom_bus.on === 'function') {
      window.__home_dom_bus.on(function () { if (!lfScanPaused()) scanLfCards(); });
    } else {
      var t = null;
      if (typeof MutationObserver !== 'undefined') {
        new MutationObserver(function () { if (!t) t = setTimeout(function () { t = null; scanLfCards(); }, 350); })
          .observe(document.body, { childList: true, subtree: true });
      }
      if (!window.__lf_scan_timer) {
        window.__lf_scan_timer = setInterval(function () {
          if (!lfScanPaused()) scanLfCards();
        }, 900);
      }
    }
    scanLfCards();
  }

  function hookFull() {
    hookLfBadges();
    Lampa.Listener.follow('full', function (e) {
      if (!e || e.type !== 'complite' || !e.data || !e.data.movie) return;
      var o = e.object;
      if (o && o.activity) addButton(e.data.movie, o.method, o.activity.render());
    });
    var a = current();
    if (a && a.component === 'full' && a.activity) addButton(a.card || a.movie, a.method, a.activity.render());
  }

  if (window.appready) hookFull();
  else Lampa.Listener.follow('app', function (e) { if (e && e.type === 'ready') hookFull(); });
})();
