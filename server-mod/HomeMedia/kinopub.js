(function () {
  'use strict';
  if (window.plugin_kinopub_ready) return;
  window.plugin_kinopub_ready = true;

  var BASE = '{localhost}';
  if (BASE.indexOf('{') === 0) BASE = location.origin;
  var API = BASE + '/kp/api/';
  var PREF_KEY = 'kp_pref_v1';

  // ---------- настройки на стороне плагина (качество) ----------
  function prefs() {
    try { return $.extend({ quality: 'auto', profile: 'main', viaServer: true, ac3: false }, JSON.parse(localStorage.getItem(PREF_KEY) || '{}')); }
    catch (e) { return { quality: 'auto', profile: 'main', viaServer: true, ac3: false }; }
  }
  function setPref(k, v) {
    var p = prefs();
    p[k] = v;
    try { localStorage.setItem(PREF_KEY, JSON.stringify(p)); } catch (e) {}
  }

  // Контроллер, в который возвращаемся из наших окон выбора. Окно выбора/модалку нельзя запоминать как «предыдущее»:
  // при вызове из штатного списка кнопок оно уже закрывается, и «Назад» уходит в пустоту.
  var lastBase = 'content';
  try {
    if (Lampa.Controller.listener && Lampa.Controller.listener.follow) {
      Lampa.Controller.listener.follow('toggle', function (e) {
        if (e && e.name && ['select', 'modal', 'loading', 'head', 'menu'].indexOf(e.name) < 0) lastBase = e.name;
      });
    }
  } catch (e) {}

  function baseCtrl() {
    var n = '';
    try { n = Lampa.Controller.enabled().name; } catch (e) {}
    return (!n || ['select', 'modal', 'loading'].indexOf(n) >= 0) ? lastBase : n;
  }

  // ---------- сеть ----------
  function hdr() { return { 'X-KP-Profile': prefs().profile }; }

  function get(path, ok, fail, timeout, stillNeeded, waitBudget, cancelToken) {
    var started = Date.now();
    var catalogue = /^items\/\d+(?:\?|$)/.test(path);
    var activity = catalogue && Lampa.Activity && Lampa.Activity.active();
    var owner = catalogue && (window.HomeUser && window.HomeUser.owner);
    var activeXhr = null;
    var pollTimer = null;
    if (cancelToken && typeof cancelToken.onCancel === 'function') {
      cancelToken.onCancel(function () {
        if (pollTimer !== null) { clearTimeout(pollTimer); pollTimer = null; }
        if (activeXhr) { try { activeXhr.abort(); } catch (e) {} activeXhr = null; }
      });
    }
    function needed() {
      if (cancelToken && cancelToken.cancelled) return false;
      if (stillNeeded && !stillNeeded()) return false;
      if (catalogue && owner !== (window.HomeUser && window.HomeUser.owner)) return false;
      if (stillNeeded) return true;
      var now = activity && Lampa.Activity.active();
      return !activity || (now && now.activity === activity.activity);
    }
    var polls = 0;
    function request() {
      if (!needed()) return;
      activeXhr = $.ajax({
        url: API + path, dataType: 'json', timeout: timeout || 60000, cache: false, headers: hdr(),
        success: function (data, status, xhr) {
          activeXhr = null;
          if (!needed()) return;
          if (catalogue && ((xhr && xhr.status === 202 && data && data.pending) || (data && data.pending === true && !data.item))) {
            polls++;
            if (polls < 35 && Date.now() - started < (waitBudget || 105000)) pollTimer = setTimeout(request, 3000);
            else if (fail) fail({ status: 504, responseJSON: { error: 'chrome_catalog_busy' } });
            return;
          }
          if (ok) ok(data, status, xhr);
        },
        error: function (xhr) { activeXhr = null; if (fail && needed()) fail(xhr); }
      });
      return activeXhr;
    }
    return request();
  }
  function post(path, data, ok, fail) {
    $.ajax({
      url: API + path, type: 'POST', contentType: 'application/json', data: JSON.stringify(data), headers: hdr(),
      dataType: 'json', timeout: 30000, success: ok, error: function (x) { if (fail) fail(x); }
    });
  }

  // ---------- авторизация (общий токен на сервере) ----------
  var authState = null; // null = неизвестно, true/false

  function checkAuth(cb) {
    $.ajax({
      url: BASE + '/kp/status', dataType: 'json', timeout: 15000, cache: false, headers: hdr(),
      success: function (d) { authState = !!d.authorized; cb(authState); },
      error: function () { cb(false); }
    });
  }

  function ensureAuth(ok) {
    checkAuth(function (a) {
      if (a) return ok();
      showAuth(ok);
    });
  }

  function deviceFacts() {
    try { return JSON.parse(AndroidJS.deviceFacts()); } catch (e) { return {}; }
  }
  function thisDev() {
    try { return AndroidJS.mcDeviceId() || ''; } catch (e) { return ''; }
  }
  function adoptDevice(profileId, done) {
    var facts = deviceFacts(), dev = thisDev();
    if (!facts.model || !dev) { done(true); return; }
    $.ajax({
      url: BASE + '/kp/device/adopt?profile=' + encodeURIComponent(profileId || prefs().profile)
        + '&dev=' + encodeURIComponent(dev)
        + '&model=' + encodeURIComponent(facts.model || '')
        + '&release=' + encodeURIComponent(facts.release || '')
        + '&android_id=' + encodeURIComponent(facts.android_id || '')
        + '&build=' + encodeURIComponent(facts.build || ''),
      dataType: 'json', timeout: 15000, cache: false, headers: hdr(),
      complete: function (x) { done(x.status === 200); }
    });
  }

  function showAuth(ok, profileId) {
    var H = profileId ? { 'X-KP-Profile': profileId } : hdr();
    var prev = baseCtrl();
    adoptDevice(profileId, function (ready) {
      if (!ready) { Lampa.Noty.show('Кинопаб: профиль закреплён за другой приставкой'); return; }
      $.ajax({
      url: BASE + '/kp/auth/start', dataType: 'json', timeout: 30000, cache: false, headers: H,
      success: function (d) {
        var html = $('<div style="text-align:center;padding:1em 0;line-height:1.6">' +
          '<div style="font-size:1.2em">Откройте на телефоне или компьютере</div>' +
          '<div style="font-size:1.5em;margin:.3em 0"><b class="kp-auth-uri"></b></div>' +
          '<div style="font-size:1.2em">и введите код</div>' +
          '<div style="font-size:3em;letter-spacing:.15em;margin-top:.2em"><b class="kp-auth-code"></b></div></div>');
        html.find('.kp-auth-uri').text(d && d.verification_uri ? String(d.verification_uri) : '');
        html.find('.kp-auth-code').text(d && d.user_code ? String(d.user_code) : '');
        var timer = setInterval(poll, Math.max(3, d.interval || 5) * 1000);
        var done = false;
        function stop() { done = true; clearInterval(timer); }
        function poll() {
          if (done) return;
          $.ajax({
            url: BASE + '/kp/auth/poll', dataType: 'json', timeout: 20000, cache: false, headers: H,
            success: function (r) {
              if (r.status === 'ok') {
                stop(); Lampa.Modal.close(); authState = true;
                Lampa.Noty.show('Кинопаб: вход выполнен');
                Lampa.Controller.toggle(prev);
                ok();
              } else if (r.status === 'expired') {
                stop(); Lampa.Modal.close(); Lampa.Noty.show('Код истёк, откройте раздел заново');
                Lampa.Controller.toggle(prev);
              }
            }
          });
        }
        Lampa.Modal.open({
          title: 'Кинопаб — вход',
          html: html,
          size: 'medium',
          onBack: function () { stop(); Lampa.Modal.close(); Lampa.Controller.toggle(prev); }
        });
      },
      error: function (x) { Lampa.Noty.show((x && x.responseJSON && x.responseJSON.error) === 'managed_chrome_session'
        ? 'Кинопаб: используется закреплённая сессия Chrome' : 'Кинопаб: сервер недоступен'); }
    }); });
  }

  // ---------- настройки устройства kino.pub (HEVC, HDR, 4K, сервер, тип потока) ----------
  var dev = null;
  var devProfile = null;

  function devLoad(cb) { cb(null); }

  function listSel(s) {
    var r = null;
    (s.value || []).forEach(function (x) { if (x.selected) r = x; });
    return r;
  }

  function applySetting(patch, done) {
    Lampa.Noty.show('Кинопаб: серверные настройки устройства отключены');
    if (done) setTimeout(done, 250);
  }

  // ---------- устройства (профили) kino.pub: подключение по коду, необязательное ----------
  function openDevices(back) {
    loadProfiles(function (list) {
      var cur = prefs().profile;
      Lampa.Select.show({
        title: 'Устройства Кинопаб',
        items: list.map(function (p) {
          return {
            title: p.label,
            subtitle: (p.authorized ? 'подключено' : 'не подключено') + (p.id === cur ? ' · используется на этом клиенте' : ''),
            p: p
          };
        }),
        onBack: function () { back(); },
        onSelect: function (a) { setTimeout(function () { deviceMenu(a.p, back); }, 300); }
      });
    });
  }

  function deviceMenu(p, back) {
    var items = [];
    if (!p.authorized) {
      items.push({ title: 'Подключить по коду', subtitle: 'код нужно ввести на kino.pub/device', act: 'connect' });
    } else {
      items.push({ title: 'Использовать на этом клиенте', act: 'use' });
      items.push({ title: 'Применить настройки профиля заново', subtitle: 'HEVC / HDR / 4K и название устройства', act: 'apply' });
      items.push({ title: 'Отключить', subtitle: 'убрать устройство из аккаунта и забыть вход', act: 'disconnect' });
    }
    items.push({ title: 'Назад', act: 'back' });

    Lampa.Select.show({
      title: p.label,
      items: items,
      onBack: function () { openDevices(back); },
      onSelect: function (a) {
        var H = { 'X-KP-Profile': p.id };
        if (a.act === 'connect') {
          showAuth(function () { setTimeout(function () { openDevices(back); }, 300); }, p.id);
        } else if (a.act === 'use') {
          setPref('profile', p.id); dev = null; authState = null;
          Lampa.Noty.show('Кинопаб: на этом клиенте используется «' + p.label + '»');
          setTimeout(function () { openDevices(back); }, 300);
        } else if (a.act === 'apply') {
          $.ajax({ url: BASE + '/kp/profile/apply', dataType: 'json', cache: false, headers: H,
            success: function () { dev = null; Lampa.Noty.show('Кинопаб: настройки профиля применены'); setTimeout(function () { openDevices(back); }, 300); },
            error: function () { Lampa.Noty.show('Кинопаб: не удалось применить'); setTimeout(function () { openDevices(back); }, 300); } });
        } else if (a.act === 'disconnect') {
          $.ajax({ url: BASE + '/kp/auth/reset', dataType: 'json', cache: false, headers: H,
            success: function (r) {
              dev = null; authState = null;
              Lampa.Noty.show(r && r.unlinked ? 'Кинопаб: устройство отключено и удалено из аккаунта' : 'Кинопаб: вход забыт (удалите устройство в кабинете kino.pub, если оно осталось)');
              setTimeout(function () { openDevices(back); }, 300);
            },
            error: function () { Lampa.Noty.show('Кинопаб: не удалось отключить'); setTimeout(function () { openDevices(back); }, 300); } });
        } else {
          openDevices(back);
        }
      }
    });
  }

  var profileList = null;

  function profileLabel() {
    var cur = prefs().profile;
    var l = cur;
    (profileList || []).forEach(function (p) { if (p.id === cur) l = p.label; });
    return l;
  }

  function loadProfiles(cb) {
    $.ajax({
      url: BASE + '/kp/profiles', dataType: 'json', timeout: 15000, cache: false,
      success: function (d) { profileList = d.profiles || []; cb(profileList); },
      error: function () { cb(profileList || []); }
    });
  }

  // Профиль выбирается для этого клиента; если он ещё не авторизован, предлагаем вход по коду
  function chooseProfile(done) {
    loadProfiles(function (list) {
      var cur = prefs().profile;
      Lampa.Select.show({
        title: 'Профиль',
        items: list.filter(function (p) { return !p.bound || p.bound === thisDev(); }).map(function (p) {
          return { title: p.label, subtitle: p.authorized ? '' : 'нужен вход по коду', v: p.id, selected: p.id === cur };
        }),
        onBack: function () { done(); },
        onSelect: function (b) {
          setPref('profile', b.v);
          dev = null;
          authState = null;
          setTimeout(function () { ensureAuth(done); }, 350);
        }
      });
    });
  }

  var settingsPrev = null;

  function openSettings() {
    // контроллер, в который возвращаемся по «Назад», запоминаем один раз, а не при каждом пересоздании списка
    var cur = Lampa.Controller.enabled().name;
    if (cur !== 'select' && cur !== 'modal') settingsPrev = cur;
    var prev = settingsPrev || 'content';
    devLoad(function (d) {
      if (!d) return Lampa.Noty.show('Кинопаб: нет связи');
      var s = d.settings;
      var q = prefs().quality;
      var items = [
        { title: 'Профиль', subtitle: profileLabel(), key: 'profile' },
        { title: 'Устройства Кинопаб', subtitle: 'подключение по коду: 1080p и 4K (необязательно)', key: 'devices' },
        { title: 'Локальная библиотека', subtitle: 'Plex и папка Wrestling: адрес вручную, включение', key: 'local' },
        { title: 'Качество', subtitle: q === 'auto' ? 'авто (максимальное)' : q, key: 'quality' },
        { title: 'Видео через сервер', subtitle: prefs().viaServer ? 'включено для внешнего плеера' : 'выключено', key: 'viaServer' },
        { title: 'AC3 по умолчанию', subtitle: prefs().ac3 ? 'включено' : 'выключено', key: 'ac3' },
        { title: 'Сервер', subtitle: (listSel(s.serverLocation) || {}).label || '', key: 'serverLocation' },
        { title: 'Тип потока', subtitle: (listSel(s.streamingType) || {}).label || '', key: 'streamingType' }
      ];
      [['mixedPlaylist', 'Смешанный плейлист']].forEach(function (t) {
        if (s[t[0]]) items.push({ title: t[1], subtitle: s[t[0]].value ? 'включено' : 'выключено', key: t[0], toggle: true });
      });
      items.push({ title: 'Выйти из аккаунта', subtitle: 'потребуется новый вход по коду', key: 'logout' });

      Lampa.Select.show({
        title: 'Кинопаб · настройки',
        items: items,
        onBack: function () { Lampa.Controller.toggle(prev); },
        onSelect: function (a) {
          if (a.key === 'local') {
            openLocalSettings(openSettings);
          } else if (a.key === 'devices') {
            openDevices(openSettings);
          } else if (a.key === 'profile') {
            chooseProfile(openSettings);
          } else if (a.key === 'viaServer') {
            setPref('viaServer', !prefs().viaServer);
            setTimeout(openSettings, 350);
          } else if (a.key === 'ac3') {
            setPref('ac3', !prefs().ac3);
            setTimeout(openSettings, 350);
          } else if (a.key === 'quality') {
            var qs = ['auto', '2160p', '1080p', '720p', '480p'];
            Lampa.Select.show({
              title: 'Качество',
              items: qs.map(function (x) { return { title: x === 'auto' ? 'авто (максимальное)' : x, v: x, selected: x === q }; }),
              onBack: function () { openSettings(); },
              onSelect: function (b) { setPref('quality', b.v); openSettings(); }
            });
          } else if (a.key === 'serverLocation' || a.key === 'streamingType') {
            Lampa.Select.show({
              title: a.title,
              items: s[a.key].value.map(function (x) { return { title: x.label, v: x.id, selected: !!x.selected }; }),
              onBack: function () { openSettings(); },
              onSelect: function (b) { var p = {}; p[a.key] = b.v; applySetting(p, openSettings, a.title); }
            });
          } else if (a.toggle) {
            var p = {};
            p[a.key] = s[a.key].value ? 0 : 1;
            applySetting(p, openSettings, a.title);
          } else if (a.key === 'logout') {
            $.ajax({ url: BASE + '/kp/auth/reset', dataType: 'json', headers: hdr(), success: function () { authState = false; dev = null; Lampa.Noty.show('Кинопаб: выход выполнен'); Lampa.Controller.toggle(prev); } });
          }
        }
      });
    });
  }

  // ---------- карточки ----------
  function splitTitle(t) {
    var p = (t || '').split(' / ');
    return { ru: p[0] || t, orig: p[1] || p[0] || t };
  }

  function toCard(it) {
    var t = splitTitle(it.title);
    var p = it.posters || {};
    var serial = it.type !== 'movie' && it.type !== '3d' && it.type !== 'concert' && it.type !== 'documovie';
    var date = it.year ? it.year + '-01-01' : '';
    var badge = '';
    if (serial && it['new'] > 0) badge = '+' + it['new'];
    else if (it.quality >= 2160) badge = '4K';

    var c = {
      id: 'kp' + it.id,
      kp_id: it.id,
      kp_type: it.type,
      title: t.ru,
      original_title: t.orig,
      img: p.medium || p.big || p.small || '',
      poster_path: '',
      backdrop_path: '',
      overview: it.plot || '',
      vote_average: it.kinopoisk_rating || it.imdb_rating || 0,
      quality: badge,
      source: 'kinopub',
      kp: it
    };

    // name и first_air_date включают в Lampa пометку «сериал», поэтому задаём их только сериалам
    if (serial) {
      c.name = t.ru;
      c.original_name = t.orig;
      c.first_air_date = date;
    } else {
      c.release_date = date;
    }
    return c;
  }

  function page(items, current, total) {
    return { results: items.map(toCard), page: current || 1, total_pages: total || 1, total_results: items.length };
  }

  // mode: watching | fresh_movie | fresh_serial | bookmark:<id>
  // Сервер сопоставляет элементы kino.pub с TMDB и отдаёт штатные карточки Lampa (с полями kp_*).
  function fetchItems(mode, pg, ok, fail, session, opts) {
    var strip = opts && opts.strip ? '&strip=' + encodeURIComponent(opts.strip) : '';
    var reqTimeout = (opts && opts.timeout) || 35000;
    $.ajax({
      url: BASE + '/kp/cards?mode=' + encodeURIComponent(mode) + '&page=' + (pg || 1) + strip + (session ? '&catalog_session='+encodeURIComponent(session) : '') + (mode === 'top_new' ? '&dev=' + encodeURIComponent((window.AndroidJS && AndroidJS.mcDeviceId && AndroidJS.mcDeviceId()) || '') : ''),
      dataType: 'json', timeout: reqTimeout, cache: false, headers: hdr(),
      success: function (d) {
        var results = (d.results || []).map(function (r) { return r.kp_legacy ? toCard(r.kp) : r; });
        if (!window.HomeUser && mode === 'history' && (pg || 1) === 1) {
          var seen = {};
          results.forEach(function (r) { seen[r.id] = 1; });
          try {
            Lampa.Favorite.get({ type: 'history' }).forEach(function (c) {
              if (!seen[c.id]) { seen[c.id] = 1; results.push(c); }
            });
          } catch (e) {}
        }
        ok({ results: results, page: d.page || pg || 1, total_pages: d.total_pages || 1, total_results: results.length, has_more:d.has_more, retry_page:d.retry_page });
      },
      error: function (x) { if (fail) fail(x); }
    });
  }

  // Штатное открытие страницы карточки Lampa
  function nativeOpen(card) {
    var method = (card.media_type === 'tv' || card.media_type === 'movie')
      ? card.media_type
      : ((card.name || card.original_name || card.first_air_date || card.number_of_seasons) ? 'tv' : 'movie');
    Lampa.Activity.push({
      url: '', component: 'full', id: card.id,
      method: method, card: card, source: card.source || 'tmdb'
    });
  }

  // ---------- воспроизведение ----------
  function externalPlayer() {
    try {
      var p = Lampa.Storage.get('player', 'inner');
      return !!p && p !== 'inner';
    } catch (e) { return false; }
  }

  if (!window.__home_state) window.__home_state = function (tl) {
    var time = (tl && tl.time) || 0, dur = (tl && tl.duration) || 0;
    var p = (tl && tl.percent) || (dur ? time / dur * 100 : 0);
    var done = dur > 0 ? ((dur - time <= Math.min(600, dur * 0.12) && time >= dur * 0.5) || p >= 90) : false;
    if (done) return { s: 'watched', p: 100, at: (tl && tl.updated) || 0 };
    if (time >= 30 || p >= 2) return { s: 'started', p: Math.max(p, 3), at: (tl && tl.updated) || 0 };
    return { s: '', p: 0, at: (tl && tl.updated) || 0 };
  };
  // карточка лежит в строке «Продолжить просмотр»: там жёлтая метка «начато» не нужна
  if (!window.__home_inCont) window.__home_inCont = function (card) {
    try { return $.trim($(card).closest('.items-line').find('.items-line__title').first().text()) === 'Продолжить просмотр'; } catch (e) { return false; }
  };

  function androidBridge() {
    return typeof AndroidJS !== 'undefined' && typeof AndroidJS.openPlayer === 'function' && Lampa.Android && typeof Lampa.Android.openPlayer === 'function';
  }

  function startPlay(playlist, index, options) {
    var cur = $.extend({}, playlist[index]);
    cur.playlist = playlist;
    if (options) $.extend(cur, options);
    Lampa.Player.play(cur);
    if (cur.home_source === 'kinopub' && cur.home_player && (cur.home_capture_pilot || androidBridge())) return;
    // Плеер сбрасывает список в момент открытия. Повторяем, пока «следующая» не начнёт его видеть.
    var tries = 0;
    var timer = setInterval(function () {
      tries++;
      try { Lampa.Player.playlist(playlist); } catch (e) {}
      var ready = false;
      try { ready = playlist.length < 2 || Lampa.PlayerPlaylist.canNext() || Lampa.PlayerPlaylist.position() > 0; } catch (e) {}
      if (ready || tries > 10) clearInterval(timer);
    }, 400);
  }

  function seasonParam(season) { return season ? '&season=' + season : ''; }

  // ---------- позиция просмотра -> сервер (общая для всех клиентов и для kino.pub) ----------
  // Штатный плагин TimeCode шлёт позицию, только если сам опознал ключ по странице/закладкам. Мы знаем
  // идентичность точно (TMDB id + сезон + серия), поэтому отправляем строку сами: раз в минуту и при закрытии.
  var posState = null;

  function samplePosition() {
    if (!posState) return;
    try {
      var cur = Lampa.Player.playdata();
      if (cur && cur.kp && cur.timeline && cur.timeline.time > 1) {
        var position = Math.round(cur.timeline.time);
        var previous = posState.seen[cur.kp.hash];
        if (previous && previous.time === position) return;
        posState.seen[cur.kp.hash] = {
          kp: cur.kp,
          time: position,
          duration: Math.round(cur.timeline.duration || 0),
          percent: cur.timeline.percent || 0,
          sampledAt: Date.now()
        };
      }
    } catch (e) {}
  }

  function pushPositions() {
    if (!posState || !posState.tmdb) return;
    var rows = [];
    Object.keys(posState.seen).forEach(function (h) {
      var r = posState.seen[h];
      if (r.pushed === r.time) return;
      r.pushed = r.time;
      var pct = r.percent || (r.duration ? r.time / r.duration * 100 : 0);
      var sn = r.kp.season || 0;
      var serial = r.kp.serial || sn > 0;
      rows.push({
        id: serial ? 'tv-' + posState.tmdb + '-s' + sn + 'e' + r.kp.video : 'movie-' + posState.tmdb,
        hash: h,
        card: posState.tmdb + '_' + (serial ? 'tv' : 'movie'),
        position: r.time,
        duration: r.duration,
        percent: Math.round(pct * 10) / 10,
        watched_at: r.sampledAt
      });
    });
    if (!rows.length) return;
    postTl(rows);
  }

  // Отметки просмотра уходят в общую таблицу сервера (/home/tl/set): у каждого действия свой event «сеанс:номер», время — момент действия
  // Приложение: отметка кладётся в ту же устойчивую очередь, что и отчёты плеера (AndroidJS.tlEnqueue). Браузер без приложения: своя очередь в localStorage
  // с повтором раз в 20 секунд; строка снимается только по ответу сервера на её собственное событие. Повтор несёт тот же event.
  var TL_SESSION = String(Date.now()), tlSeq = 0, TLQ = 'home_tl_q_v1', TLQ_TTL = 7 * 24 * 3600 * 1000;
  var TLQA = 'home_tl_q_arch_v1', memQ = null;           // memQ — очередь, которую не удалось записать в localStorage (остаётся в памяти страницы)
  function tlq() { if (memQ) return memQ; try { return JSON.parse(localStorage.getItem(TLQ) || '{}') || {}; } catch (e) { return {}; } }
  function tlqSave(q) { try { localStorage.setItem(TLQ, JSON.stringify(q)); memQ = null; return true; } catch (e) { memQ = q; return false; } }
  // недоставленное (срок вышел, сервер отклонил) не исчезает молча: уходит в ограниченный архив с причиной и исходными event/u
  function tlqArchive(row, reason) {
    try {
      var a = JSON.parse(localStorage.getItem(TLQA) || '[]') || [];
      a.push({ row: row, reason: reason, at: Date.now() }); localStorage.setItem(TLQA, JSON.stringify(a.slice(-50)));
    } catch (e) {}
  }
  function tlqFlush() {
    var q = tlq(), keys = Object.keys(q), now = Date.now(), rows = [];
    keys.forEach(function (k) { if (now - (q[k]._t || 0) > TLQ_TTL) { tlqArchive(q[k], 'ttl'); delete q[k]; } else rows.push(q[k]); });
    tlqSave(q);
    if (!rows.length) return;
    $.ajax({ url: BASE + '/home/tl/set', type: 'POST', contentType: 'application/json', data: JSON.stringify({ rows: rows.map(function (r) { var c = $.extend({}, r); delete c._t; return c; }) }), timeout: 20000,
      success: function (d) {
        var st = {}; try { ((d && d.results) || []).forEach(function (x) { st[x.h + '|' + (x.event || '')] = x.status; }); } catch (e) {}
        var cur = tlq();
        rows.forEach(function (r) {
          var s = st[r.h + '|' + r.event], k = r.h + '|' + r.id;
          if (!cur[k] || cur[k].event !== r.event) return;
          if (s === 'accepted' || s === 'duplicate' || s === 'stale') delete cur[k];
          else if (s === 'invalid') { tlqArchive(cur[k], 'invalid'); delete cur[k]; }
        });
        tlqSave(cur);
      } });
  }
  setInterval(tlqFlush, 20000); setTimeout(tlqFlush, 4000);
  function postTl(rows) {
    var out = rows.map(function (r) {
      return { id: r.id, h: r.hash, c: r.card, t: r.position || 0, d: r.duration || 0, p: r.percent || 0, u: r.watched_at || Date.now(),
               event: (r.manual ? 'manual:' : '') + TL_SESSION + ':' + (++tlSeq), session: TL_SESSION, op: r.op || (r.duration > 0 && r.percent >= 90 ? 'completed' : 'progress') };
    });
    try {
      if(window.HomeUser && window.AndroidJS && typeof AndroidJS.tlEnqueueOwned==='function'){if(AndroidJS.tlEnqueueOwned(JSON.stringify(out),JSON.stringify(HomeUser.owner)))return out;}
      else if (window.AndroidJS && typeof AndroidJS.tlEnqueue === 'function' && AndroidJS.tlEnqueue(JSON.stringify(out))) return out;
    } catch (e) {}
    var q = tlq(); out.forEach(function (r) { r._t = Date.now(); q[r.h + '|' + r.id] = r; });
    tlqSave(q);                 // при сбое записи очередь остаётся в памяти страницы (memQ) и повторяется; без памяти страницы действие уже не сохранить
    tlqFlush();
    return out;
  }

  window.__homeTlQ = { post: postTl, flush: tlqFlush, pending: function(card){var q=tlq();return Object.keys(q).some(function(k){return !q[k].c||q[k].c===card;});} };          // для проверок: отправка отметки и сброс резервной очереди

  // Share one confirmation poll when a whole season is marked at once.
  var markWaiters=[],markPollTimer=0;
  function finishWaiter(w, ok) { if (typeof w.done === 'function') w.done(!!ok); }
  function clearEpisodeMarkWaiters() {
    if (markPollTimer) { clearTimeout(markPollTimer); markPollTimer = 0; }
    markWaiters.forEach(function (w) { finishWaiter(w, false); });
    markWaiters = [];
  }
  function pollEpisodeMarks(){
    markPollTimer=0;
    if(!markWaiters.length)return;
    $.ajax({url:BASE+'/home/tl/all',dataType:'json',cache:false,timeout:3000,
      success:function(d){finish(d.rows||[]);},error:function(){finish([]);}});
    function finish(rows){
      var byId={};rows.forEach(function(r){if(r.id)byId[r.id]=r;});
      var pending=[];var callbacks=[];
      markWaiters.forEach(function(w){
        if(w.token&&(!window.HomeUser||HomeUser.owner.token!==w.token)){callbacks.push(function(){finishWaiter(w,false);});return;}
        var found=byId[w.sent.id];
        if(found&&found.u>=w.sent.u){
          var confirmed=found.op===w.sent.op;
          if(confirmed)try{var tl=Lampa.Timeline.view(w.sent.h);tl.time=found.t;tl.duration=found.d;tl.percent=found.p;tl.updated=found.u;tl.received=true;Lampa.Timeline.update(tl);}catch(e){}
          callbacks.push(function(){finishWaiter(w,confirmed);});
        }else if(Date.now()>=w.deadline)callbacks.push(function(){finishWaiter(w,false);});
        else pending.push(w);
      });
      markWaiters=pending;
      callbacks.forEach(function(f){f();});
      if(markWaiters.length&&!markPollTimer)markPollTimer=setTimeout(pollEpisodeMarks,450);
    }
  }
  window.HomeEpisodeMark=function(row,done){
    row.manual=true;
    var sent=postTl([row]);
    if(!sent||!sent.length){finishWaiter({done:done},false);return;}
    markWaiters.push({sent:sent[0],deadline:Date.now()+14000,token:window.HomeUser&&HomeUser.owner.token,done:done});
    if(!markPollTimer)markPollTimer=setTimeout(pollEpisodeMarks,150);
  };
  window.__homeClearEpisodeMarks=clearEpisodeMarkWaiters;

  function nativeOwnsProgress() { return !!(window.AndroidJS && AndroidJS.tlEnqueue); }
  function startPositionPush(item, season, playlist, card) {
    if (nativeOwnsProgress()) { posState = null; return; }
    stopPositionPush(false);
    var tmdbStr = validTmdbId(card);
    var tmdb = tmdbStr ? parseInt(tmdbStr, 10) : 0;
    // многосерийные «фильмы» имеют свой ключ и в общую схему не входят
    var native = playlist.length && playlist[0].kp && playlist[0].kp.native;
    posState = { tmdb: tmdb || 0, season: season, seen: {}, timer: null, sampler: null, enabled: !!(tmdb && native) };
    if (!posState.enabled) return;
    posState.sampler = setInterval(samplePosition, 10000);
    posState.timer = setInterval(function () { samplePosition(); pushPositions(); }, 60000);
  }

  function stopPositionPush(final) {
    if (!posState) return;
    clearInterval(posState.sampler);
    clearInterval(posState.timer);
    if (final && posState.enabled) {
      samplePosition();
      pushPositions();
    }
    posState = null;
  }

  function nativeHash(item, season, v, count, card) {
    var orig = '';
    if (card) orig = (season ? card.original_name : card.original_title) || card.original_name || card.original_title || '';
    if (!orig) orig = splitTitle(item.title).orig || '';
    // многосерийные «фильмы» (части) оставляем со своим ключом
    if (!season && count > 1) return Lampa.Utils.hash('kp' + v.id);
    if (!orig) return Lampa.Utils.hash('kp' + v.id);
    return Lampa.Utils.hash(season ? [season, season > 10 ? ':' : '', v.number, orig].join('') : orig);
  }

  function kinoWebUrl(item, season, video) {
    var id = String((item && item.id) || '');
    var episode = String((video && video.number) || '');
    if (!/^[1-9]\d*$/.test(id) || !/^[1-9]\d*$/.test(episode) || !/^\d+$/.test(String(season))) return null;
    return 'https://kino.watch/item/view/' + id + '/s' + season + 'e' + episode;
  }

  function validTmdbId(card) {
    return card && !card.kp_legacy && !card.provider && (!card.source || card.source === 'tmdb')
      && /^[1-9]\d{0,11}$/.test(String(card.id || '')) ? String(card.id) : '';
  }

  function kinoAudioTracks(video) {
    var audios = video && Array.isArray(video.audios) ? video.audios : [];
    var allowAc3 = typeof prefs === 'function' && !!prefs().ac3;
    var mapped = audios.filter(function (audio) {
      if (!audio) return false;
      if (!allowAc3 && /^(?:ac3|eac3|ec3|a52)$/i.test(String(audio.codec || '').replace(/[ ._-]/g, ''))) return false;
      return true;
    }).map(function (audio) {
      var lang = String(audio.lang || '').trim().toLowerCase().split(/[-_]/)[0] || 'und';
      var isRu = lang === 'ru' || lang === 'rus';
      var fallback = isRu ? 'Русская дорожка' : (lang === 'en' || lang === 'eng' ? 'English' : lang.toUpperCase());
      var type = String((audio.type && audio.type.title) || fallback);
      var author = String((audio.author && audio.author.title) || '');
      var index = parseInt(audio.index, 10);
      return { index: index, key: type + '|' + author, lang: lang, isRu: isRu };
    }).filter(function (track) { return track.index > 0 && track.index <= 1000; });
    mapped.sort(function (a, b) { return (a.isRu === b.isRu) ? 0 : (a.isRu ? -1 : 1); });
    return mapped;
  }

  var playbackAttempt = 0;
  var playbackTicket = '';
  var lastAttempt = '';
  var playbackPreparation;

  function showKinoPreparation(message, cancel, onClose) {
    if (playbackPreparation) playbackPreparation();
    if (!Lampa.Modal || !Lampa.Modal.render) {
      Lampa.Noty.show(message);
      return function () {};
    }
    var wrap = $('<div class="kp-preparation-box"></div>');
    var status = $('<p class="kp-preparation" role="status" aria-live="polite" style="margin:0 0 .8em"></p>').text(message);
    var barBg = $('<div style="width:100%;height:6px;background:rgba(255,255,255,.16);border-radius:3px;overflow:hidden;margin-bottom:.55em"></div>');
    var barFill = $('<div style="width:0%;height:100%;background:#f9a825;transition:width 1s linear"></div>');
    var countdown = $('<div style="font-size:.9em;opacity:.75">Осталось примерно: 90 с</div>');
    if (barBg.append) barBg.append(barFill);
    if (wrap.append) { wrap.append(status); wrap.append(barBg); wrap.append(countdown); }
    var startedAt = Date.now();
    var prepTimer = typeof setInterval === 'function' ? setInterval(function () {
      var elapsed = Math.min(90, Math.floor((Date.now() - startedAt) / 1000));
      var left = Math.max(0, 90 - elapsed);
      if (barFill.css) barFill.css('width', Math.min(100, Math.round((elapsed / 90) * 100)) + '%');
      countdown.text(left > 0 ? ('Осталось примерно: ' + left + ' с') : 'Ещё немного, завершается загрузка…');
    }, 1000) : null;
    function close() {
      if (playbackPreparation !== close) return;
      playbackPreparation = null;
      if (prepTimer && typeof clearInterval === 'function') clearInterval(prepTimer);
      if (onClose) onClose();
      var modal = Lampa.Modal.render();
      if (modal && modal.find('.kp-preparation')[0] === status[0]) Lampa.Modal.close();
    }
    function abort() { close(); cancel(); }
    close.update = function (message) {
      if (playbackPreparation === close && status.text() !== message) status.text(message);
    };
    playbackPreparation = close;
    Lampa.Modal.open({ title:'Кинопаб', size:'medium', html:wrap,
      buttons:[{name:'Отмена', onSelect:abort}], onBack:abort });
    return close;
  }

  function closeKinoPlayback(ticket) {
    if (!ticket) return;
    if (playbackTicket === ticket) { playbackTicket = ''; lastAttempt = ''; }
    $.ajax({ url: BASE + '/kp/playback/stop?ticket=' + encodeURIComponent(ticket), type: 'POST', headers: hdr(), timeout: 5000 });
  }

  window.__kp_release = function () {
    playbackAttempt++;
    if (playbackPreparation) playbackPreparation();
    closeKinoPlayback(playbackTicket);
  };
  window.__kp_playback_failed = function (data) {
    var match = data && String(data.url || '').match(/\/kp\/stream\/([0-9a-f]{64})\//);
    if (match && match[1] === playbackTicket) closeKinoPlayback(playbackTicket);
  };
  window.__kp_native_exit = function (ticket) {
    if (ticket === playbackTicket) closeKinoPlayback(ticket);
  };

  function chromeSignInFromCard(current, resume, back) {
    var session, challenge = '', closed = false, busy = false, opened = false;
    var controller = baseCtrl(), html, status;
    function valid() { return !closed && current(); }
    function request(body, done) {
      body.revision = session.revision;
      $.ajax({ url: BASE + '/kp/chrome/session', type: 'POST', contentType: 'application/json',
        data: JSON.stringify(body), dataType: 'json', timeout: body.applyNow ? 55000 : 45000,
        success: done, error: function (xhr) { done(xhr.responseJSON || {error:'browser_unavailable'}); } });
    }
    function cancel(ticket) {
      if (ticket) request({action:'cancel', challenge:ticket}, function () {});
    }
    function close() {
      closed = true;
      if (opened) { Lampa.Modal.close(); opened = false; }
      if (current()) Lampa.Controller.toggle(controller);
    }
    function abort() {
      close(); cancel(challenge);
      if (current()) back();
    }
    function button(label, action) {
      return $('<button type="button" class="selector full-start__button"></button>').text(label)
        .on('click hover:enter', function (event) { event.preventDefault(); action(); });
    }
    function done(answer) {
      busy = false;
      if (!valid()) { if (answer.state === 'code_required') cancel(answer.challenge); return; }
      if (answer.state === 'active') { challenge = ''; return paintQuality(); }
      if (answer.state === 'code_required') { challenge = answer.challenge; return paint(); }
      var messages = { login_rejected:'Проверьте логин и пароль', credentials_required:'Введите логин и пароль',
        code_rejected:'Кинопаб не принял код', challenge_expired:'Код истёк. Войдите заново',
        chrome_busy:'Chrome занят. Повторите', login_limit:'Повторите через минуту', binding_conflict:'Привязка изменилась' };
      if (challenge && !answer.can_retry && answer.error !== 'chrome_busy') { challenge = ''; paint(); }
      status.text(messages[answer.error] || 'Кинопаб недоступен');
    }
    function submit(body) {
      if (busy || !valid()) return;
      busy = true; status.text('Ожидаем ответ Кинопаба…'); request(body, done);
    }
    function refreshFocus() {
      Lampa.Controller.collectionSet(html);
      var first = html.find('.selector').first();
      if (first.length) Lampa.Controller.collectionFocus(first[0], html);
    }
    function paint() {
      html.empty();
      var first = $('<input class="selector" type="text" autocomplete="off">')
        .attr('aria-label', challenge ? 'Шестизначный код' : 'Логин').attr('placeholder', challenge ? 'Шестизначный код' : 'Логин');
      var password = $('<input class="selector" type="password" autocomplete="off" placeholder="Пароль" aria-label="Пароль">');
      var remember = false;
      function enter() {
        if (busy) return;
        var value = String(first.val() || '').trim();
        if (challenge) {
          if (!/^\d{6}$/.test(value)) return status.text('Введите шесть цифр');
          submit({action:'code', challenge:challenge, code:value});
        } else {
          var secret = password.val();
          if (!value || !secret) return status.text('Введите логин и пароль');
          password.val(''); submit({action:'start', login:value, password:secret, remember:remember});
        }
      }
      if (challenge) first.attr({inputmode:'numeric', maxlength:6});
      first.add(password).on('hover:enter', function () { this.focus(); });
      html.append(first);
      if (!challenge) {
        var save = button('Запомнить пароль · нет', function () {
          remember = !remember; save.text(remember ? 'Запомнить пароль · да' : 'Запомнить пароль · нет');
        });
        html.append(password, save);
      }
      status = $('<p role="status"></p>');
      html.append(status, button(challenge ? 'Подтвердить' : 'Войти', enter), button('Отмена', abort));
      if (opened) refreshFocus();
    }
    function paintQuality() {
      html.empty();
      var limit = session.max_height === 2160 ? 'до 4K' : session.max_height === 1080 ? 'до 1080p' : 'по настройке Chrome';
      status = $('<p role="status"></p>').text('Качество ' + limit);
      function proceed() { close(); if (current()) resume(); }
      html.append(status);
      [1080, 2160].forEach(function (height) {
        html.append(button(height === 2160 ? 'До 4K' : 'До 1080p', function () {
          if (busy || !valid()) return;
          busy = true;
          if (height === 2160) status.text('Включаем 4K в Chrome…');
          request({action:'quality', maxHeight:height, applyNow:height === 2160}, function (answer) {
            busy = false;
            if (!valid()) return;
            if (answer.max_height === height && (height !== 2160 || answer.quality_4k === 'confirmed')) proceed();
            else status.text(height === 2160 ? '4K пока не подтверждён. Повторите или выберите 1080p' : 'Не удалось сохранить качество');
          });
        }));
      });
      html.append(button('Отмена', abort)); refreshFocus();
    }
    $.ajax({ url: BASE + '/kp/chrome/session', dataType: 'json', timeout: 5000, cache: false,
      success: function (data) {
        if (!valid()) return;
        if (!data || !data.assigned || !data.sign_in) {
          Lampa.Noty.show('Кинопаб: вход для этой приставки недоступен'); return back();
        }
        session = data;
        html = $('<div class="kp-chrome-login" style="display:grid;gap:.65em"></div>'); paint();
        Lampa.Modal.open({title:'Вход в Кинопаб', html:html, size:'medium', onBack:abort}); opened = true;
        request({action:'pending'}, function (answer) {
          if (!valid() || busy) return;
          if (answer.state === 'code_required') done(answer);
          else if (data.can_recover && data.state === 'login_required' && answer.state === 'no_challenge') submit({action:'recover'});
        });
      }, error: function () { if (valid()) { Lampa.Noty.show('Кинопаб недоступен'); back(); } }
    });
  }

  function resolveKinoRowTimeline(item, row, current, serial, cardKey, tmdb, restart, checkpoint, track, card) {
    var v = row.video, tracks = kinoAudioTracks(v);
    var matching = current ? track : track && tracks.find(function (t) { return t.key === track.key; });
    var choice = (matching || tracks[0] || {}).index || 0;
    var hash = String(nativeHash(item, row.season, v, row.count, card));
    var timeline = Lampa.Timeline.view(hash);
    var resume = { src: 'kinopub', item: item.id, season: row.season, ep: serial || row.count > 1 ? v.number : undefined, voice: choice || undefined };
    var identity = 'tl-' + hash;
    var validSe = row.season >= 0 && row.season <= 999 && Number(v.number) >= 0 && Number(v.number) <= 9999;
    if (tmdb && serial && validSe) identity = 'tv-' + tmdb + '-s' + row.season + 'e' + v.number;
    if (tmdb && !serial && row.count === 1) identity = 'movie-' + tmdb;
    if (current && !restart && checkpoint && !checkpoint.done
        && (!checkpoint.id || checkpoint.id === identity)
        && ((!serial && row.count === 1) || Number(checkpoint.ep) === Number(v.number))
        && (!serial || Number(checkpoint.season) === row.season)
        && Number(timeline && timeline.time || 0) === 0 && !Number(timeline && timeline.updated || 0)) {
      var checkpointTime = Number(checkpoint.pos);
      var checkpointDuration = Number(checkpoint.dur);
      if (checkpointTime >= 1 && checkpointDuration <= 86400 && checkpointTime < checkpointDuration * .9) {
        timeline = $.extend({}, timeline, { hash: hash, time: checkpointTime, duration: checkpointDuration,
          percent: checkpointTime / checkpointDuration * 100 });
      }
    }
    var timelineTime = Number(timeline && timeline.time);
    var timelinePercent = Number(timeline && timeline.percent) || 0;
    var savedPosition = !restart && timelineTime >= 1 && timelineTime <= 86400 && timelinePercent < 90
      ? Math.round(timelineTime * 1000) : 0;
    var timelineDuration = Number(timeline && timeline.duration);
    var rawDuration = timelineDuration >= 1 && timelineDuration <= 86400 ? timelineDuration
      : (v && Number(v.duration) >= 1 && Number(v.duration) <= 86400 ? Number(v.duration) : 0);
    return {
      choice: choice, hash: hash, identity: identity, resume: resume, timeline: timeline,
      savedPosition: savedPosition, expectedDurationMs: rawDuration > 0 ? Math.round(rawDuration * 1000) : 0
    };
  }

  function playKinoEpisode(item, season, video, track, back, restart, checkpoint, afterSignIn, card) {
    var mine = ++playbackAttempt;
    var activity = Lampa.Activity.active();
    var owner = window.HomeUser && HomeUser.owner;
    function current() { return mine === playbackAttempt && activity === Lampa.Activity.active() && owner === (window.HomeUser && HomeUser.owner); }
    var serial = !!(item.seasons && item.seasons.length);
    var rows = [];
    if (serial) {
      item.seasons.slice().sort(function (a, b) { return a.number - b.number; }).forEach(function (s) {
        if (Number(s.number) === 0 && Number(season) !== 0) return;
        (Array.isArray(s.episodes) ? s.episodes : []).slice().sort(function (a, b) { return a.number - b.number; }).forEach(function (v) {
          rows.push({ season: Number(s.number), video: v, count: (s.episodes || []).length });
        });
      });
    } else {
      (item.videos || [video]).forEach(function (v) { rows.push({ season: 0, video: v, count: (item.videos || [video]).length }); });
    }
    var startIdx = rows.findIndex(function (r) { return r.season === Number(season) && Number(r.video.number) === Number(video.number); });
    if (startIdx < 0) { return Lampa.Noty.show('Кинопаб: серия не найдена'); }
    var tmdb = validTmdbId(card);
    var cardKey = tmdb ? tmdb + '_' + (serial ? 'tv' : 'movie') : '';
    var frozenStart = resolveKinoRowTimeline(item, rows[startIdx], true, serial, cardKey, tmdb, restart, checkpoint, track, card);
    var requestedPositionMs = restart ? 0 : frozenStart.savedPosition;
    var voice = track ? track.index : 0;
    var params = 'id=' + item.id + '&season=' + season + '&episode=' + video.number + '&voice=' + voice + '&serial=' + serial
      + '&position_ms=' + requestedPositionMs + '&restart=' + (!!restart) + '&allow_ac3=' + (typeof prefs === 'function' && !!prefs().ac3);
    if (frozenStart.expectedDurationMs > 0) params += '&expected_duration_ms=' + frozenStart.expectedDurationMs;
    if (/^[0-9a-f]{64}$/.test(playbackTicket || '')) params += '&replace_ticket=' + encodeURIComponent(playbackTicket);
    else if (/^[0-9a-f]{32}$/i.test(lastAttempt || '')) params += '&replace_attempt=' + encodeURIComponent(lastAttempt);
    var catalogTmdb = kinoCatalogTmdb(card);
    if (catalogTmdb) params += '&tmdb=' + catalogTmdb;
    var title = item.title || (card && (card.original_title || card.original_name || card.title || card.name));
    if (title) params += '&title=' + encodeURIComponent(Array.from(splitTitle(title).ru.trim()).slice(0, 160).join(''));
    var pollTimer, pollRequest, startXhr = null;
    var finishPreparation = showKinoPreparation(serial ? 'Подготавливаем сезон ' + season + ', серия ' + video.number + '…' : 'Подготавливаем фильм…', function () {
      if (!current()) return;
      playbackAttempt++;
      back();
    }, function () {
      if (pollTimer !== undefined) clearTimeout(pollTimer);
      if (pollRequest) pollRequest.abort();
      if (startXhr) { try { startXhr.abort(); } catch (e) {} startXhr = null; }
    });
    if (finishPreparation.update && window.crypto && window.crypto.getRandomValues) {
      var attempt = Array.from(window.crypto.getRandomValues(new Uint8Array(16)),
        function (byte) { return byte.toString(16).padStart(2, '0'); }).join('');
      lastAttempt = attempt;
      params += '&attempt=' + attempt;
      var stages = { browser: 'Открываем Кинопаб…',
        card: serial ? 'Открываем карточку сериала…' : 'Открываем карточку фильма…',
        season: 'Открываем сезон ' + season + '…', episode: 'Открываем серию ' + video.number + '…',
        video: 'Готовим видео…' };
      function pollPreparation() {
        if (!current() || playbackPreparation !== finishPreparation) return;
        var videoStage = false;
        pollRequest = $.ajax({
          url: BASE + '/kp/playback/preparation?attempt=' + attempt, headers: hdr(), timeout: 1700,
          success: function (answer) {
            if (current() && answer && Object.prototype.hasOwnProperty.call(stages, answer.stage)) {
              finishPreparation.update(stages[answer.stage]);
              videoStage = answer.stage === 'video';
            }
          },
          complete: function (xhr) {
            pollRequest = null;
            if (!videoStage && current() && playbackPreparation === finishPreparation
                && xhr.status !== 400 && xhr.status !== 401 && xhr.status !== 403 && xhr.status !== 404)
              pollTimer = setTimeout(pollPreparation, 1800);
          }
        });
      }
      pollTimer = setTimeout(pollPreparation, 1800);
    }
    startXhr = $.ajax({
      url: BASE + '/kp/playback/start?' + params, type: 'POST', dataType: 'json', timeout: 125000, headers: hdr(),
      success: function (answer) {
        startXhr = null;
        finishPreparation();
        var ticket = answer && answer.ticket;
        if (!current()) {
          if (/^[0-9a-f]{64}$/.test(ticket || '')) closeKinoPlayback(ticket);
          return;
        }
        if (!/^[0-9a-f]{64}$/.test(ticket || '')) return Lampa.Noty.show('Кинопаб: сервер не выдал поток');
        playbackTicket = ticket;
        lastAttempt = '';
        var from = Math.max(0, startIdx - 10);
        var selected = rows[startIdx];
        var titleText = splitTitle(item.title || (card && (card.title || card.name))).ru;
        var qh = Number(answer && answer.quality_height || 0);
        var qLabel = qh >= 2160 ? '4K' : qh >= 1080 ? 'FHD' : qh >= 720 ? 'HD' : qh > 0 ? 'SD' : '';
        var meta = [];
        var playlist = rows.slice(from, startIdx + 90).map(function (row) {
          var v = row.video, isCurrent = row === selected;
          var info = isCurrent ? frozenStart : resolveKinoRowTimeline(item, row, false, serial, cardKey, tmdb, false, checkpoint, track, card);
          if (qLabel && info && info.resume) info.resume.q = qLabel;
          var name = serial ? titleText + ' · S' + row.season + 'E' + v.number : (v.title || titleText);
          meta.push({ id: info.identity, h: info.hash, c: info.identity.indexOf('tl-') === 0 ? '' : cardKey, r: info.resume,
            capture_resume_ms: serial && answer.capture_pilot === true ? info.savedPosition : undefined });
          var entry = {
            title: name, hls_type: 'hlsjs', season: row.season, episode: v.number,
            url: BASE + '/kp/stream/' + ticket + '/' + row.season + '/' + v.number + '/' + info.choice + '/index.m3u8',
            home_source: 'kinopub', home_player: true,
            timeline: info.timeline, hs: info.resume,
            kp: { item: item.id, season: row.season, video: v.number, hash: info.hash, serial: serial, native: !!cardKey && (serial || row.count === 1) }
          };
          if (isCurrent && restart) {
            entry.home_start_mode = 'restart';
            entry.timeline = $.extend({}, info.timeline, { time: 0, percent: 0 });
          }
          return entry;
        });
        if (cardKey) { window.__apKey = cardKey; window.__apKeyAt = Date.now(); }
        var posMs = (answer.position_ms != null ? answer.position_ms : answer.capture_position_ms) || 0;
        var startOffsetMs = answer.start_offset_ms || 0;
        var durMs = (answer.duration_ms != null ? answer.duration_ms : answer.capture_duration_ms) || 0;
        var voiceId = (answer.voice != null ? answer.voice : answer.capture_voice) || 0;
        var voicesList = answer.voices || answer.capture_voices || [];
        try {
          startPlay(playlist, startIdx - from, { card: tmdb ? card : undefined, home_base: BASE, home_source: 'kinopub', home_player: true,
            home_mime: 'application/x-mpegURL', home_capture_pilot: answer.capture_pilot === true,
            home_capture_position_ms: posMs,
            home_capture_start_offset_ms: startOffsetMs,
            home_capture_duration_ms: durMs,
            home_capture_voice: voiceId, home_capture_voices: JSON.stringify(voicesList),
            home_start_mode: restart ? 'restart' : 'resume',
            tl_meta: JSON.stringify(meta) });
          if (answer.capture_pilot !== true) startPositionPush(item, season, playlist, card);
          Lampa.Player.callback(function () {
            stopPositionPush(true);
            closeKinoPlayback(ticket);
            back();
          });
        } catch (e) {
          closeKinoPlayback(ticket);
          Lampa.Noty.show('Кинопаб: не удалось открыть плеер');
          back();
        }
      },
      error: function (xhr) {
        startXhr = null;
        finishPreparation();
        if (!current()) return;
        var code = xhr && xhr.responseJSON && xhr.responseJSON.error;
        if (code === 'browser_login' && !afterSignIn) return chromeSignInFromCard(current, function () {
          playKinoEpisode(item, season, video, track, back, restart, checkpoint, true, card);
        }, back);
        var messages = { browser_capacity: 'все серверные браузеры заняты', browser_login: 'войдите в KinoPub на сервере',
          browser_unavailable: 'браузер недоступен. Повторите запуск позже',
          browser_timeout: 'браузер не ответил вовремя. Попробуйте снова',
          capture_timeout: 'поток не подготовился вовремя. Попробуйте снова',
          chrome_playback_unconfigured: 'на Lampac не настроено воспроизведение через Chrome',
          chrome_slot_unassigned: 'этой приставке не назначен браузер KinoPub',
          chrome_navigation_unavailable: 'не удалось найти ссылку на выбранное видео',
          chrome_player_control_unavailable: 'не удалось запустить веб-плеер',
          chrome_video_not_ready: 'веб-плеер не загрузил видео. Попробуйте снова',
          capture_4k_unavailable: 'Chrome не получил исходное видео 4K',
          capture_1080p_unavailable: 'Chrome не получил исходное видео Full HD',
          audio_unavailable: 'нет подходящей озвучки', user_banned: 'аккаунт заблокирован',
          device_limit: 'достигнут лимит одновременных устройств KinoPub',
          no_access: 'нет доступа к видео (проверьте подписку или вход)',
          rate_limited: 'слишком много запросов к KinoPub, повторите позже',
          catalogue_queue_full: 'очередь каталога переполнена, повторите позже',
          hls_unavailable: 'нет доступного потока HLS', profile_forbidden: 'воспроизведение недоступно в детском профиле' };
        Lampa.Noty.show('Кинопаб: ' + (messages[code] || 'не удалось подготовить видео'));
        if (activity === Lampa.Activity.active() && owner === (window.HomeUser && HomeUser.owner)) back();
      }
    });
  }

  function openKinoAudio(item, season, video, back, restart, savedVoice, checkpoint, card) {
    if (!kinoWebUrl(item, season, video)) return Lampa.Noty.show('Кинопаб: видео недоступно');
    if (window.HomeUser && HomeUser.owner.profile.is_child)
      return Lampa.Noty.show('Кинопаб: воспроизведение недоступно в детском профиле');
    var tracks = kinoAudioTracks(video);
    var saved = tracks.find(function (t) { return String(t.index) === String(savedVoice); });
    var track = item.capture_card === true && /^\d{1,4}$/.test(String(savedVoice)) && Number(savedVoice) <= 1000
      ? { index: Number(savedVoice) } : saved || tracks[0];
    if (item && item.voices_state === 'pending_playback' && !tracks.length && !savedVoice) {
      Lampa.Noty.show('Кинопаб: озвучки уточняются при запуске');
    }
    function launch(loaded) { return playKinoEpisode(loaded, season, video, track, back, restart, checkpoint, false, card); }
    var seasons = (item.seasons || []).slice().sort(function (a, b) { return a.number - b.number; });
    var si = seasons.findIndex(function (s) { return s.number === season; });
    var rawEps = si >= 0 && Array.isArray(seasons[si].episodes) ? seasons[si].episodes : [];
    var episodes = rawEps.slice().sort(function (a, b) { return a.number - b.number; });
    var neighbors = [];
    if (item.capture_card === true && episodes.length) {
      if (episodes[episodes.length - 1].number === video.number && seasons[si + 1]) neighbors.push(seasons[si + 1]);
      if (episodes[0].number === video.number && seasons[si - 1]) neighbors.push(seasons[si - 1]);
    }
    neighbors = neighbors.filter(function (s) { return s && !(Array.isArray(s.episodes) && s.episodes.length); });
    if (!neighbors.length) return launch(item);
    var attempt = ++playbackAttempt, activity = Lampa.Activity.active(), owner = window.HomeUser && HomeUser.owner;
    var deadline = Date.now() + 12000;
    function current() { return attempt === playbackAttempt && activity === Lampa.Activity.active() && owner === (window.HomeUser && HomeUser.owner); }
    var finishPreparation = showKinoPreparation('Загружаем соседний сезон…', function () {
      if (!current()) return;
      playbackAttempt++;
      back();
    });
    function prepare(loaded) {
      if (!current()) return finishPreparation();
      var next = neighbors.shift();
      var remaining = deadline - Date.now();
      if (!next || remaining <= 0) { finishPreparation(); return launch(loaded); }
      withKinoSeason(loaded, next, card, prepare, function () {
        // The current episode remains playable when adjacent catalogue data is unavailable.
        prepare(loaded);
      }, remaining, current, null, Math.min(14000, remaining));
    }
    return prepare(item);
  }

  // «Продолжить» из карточки (continue.js): та же серия или следующая, если эта досмотрена
  window.HomeSrc = window.HomeSrc || {};
  function kinoCatalogTmdb(card) {
    return validTmdbId(card);
  }

  function kinoDetailsPath(id, season, card) {
    var title = card && (card.title || card.name || card.original_title || card.original_name);
    var query = ['catalog_season=' + season];
    var tmdb = kinoCatalogTmdb(card);
    if (tmdb) {
      var media = season > 0 ? 'tv' : card.media_type || card.type;
      if (media !== 'movie' && media !== 'tv') media = card.name || card.original_name ? 'tv' : 'movie';
      query.push('catalog_tmdb=' + tmdb, 'catalog_media=' + media);
    }
    if (typeof title === 'string' && title.trim())
      query.push('catalog_title=' + encodeURIComponent(Array.from(title.trim()).slice(0,160).join('')));
    return 'items/' + id + '?' + query.join('&');
  }

  function withKinoSeason(item, season, card, ok, fail, waitBudget, current, cancelToken, reqTimeout) {
    if (!season) return fail();
    var eps = Array.isArray(season.episodes) ? season.episodes : [];
    if (eps.length) return ok(item, season);
    get(kinoDetailsPath(item.id, season.number, card), function (d) {
      var loaded = d && d.item && d.item.seasons && d.item.seasons.find(function (s) { return s.number === season.number; });
      var loadedEps = Array.isArray(loaded && loaded.episodes) ? loaded.episodes : [];
      if (!loaded || !loadedEps.length) return fail();
      season.episodes = loadedEps;
      var merged = (item.seasons || []).map(function (s) { return s.number === loaded.number ? loaded : s; });
      ok($.extend({}, item, { seasons: merged }), loaded);
    }, fail, reqTimeout || 14000, current, waitBudget, cancelToken);
  }

  function nextKinoEpisode(seasons, season, episode) {
    var si = seasons.findIndex(function (s) { return s.number === season; });
    if (si < 0) return undefined;
    var eps = (Array.isArray(seasons[si].episodes) ? seasons[si].episodes : []).slice().sort(function (a, b) { return a.number - b.number; });
    var ei = eps.findIndex(function (e) { return e.number === episode; });
    if (ei < 0) return undefined;
    if (ei + 1 < eps.length) return { season: seasons[si].number, ep: eps[ei + 1].number };
    var next = seasons[si + 1];
    if (!next) return null;
    var nextEps = (Array.isArray(next.episodes) ? next.episodes : []).slice().sort(function (a, b) { return a.number - b.number; });
    var first = (nextEps[0] && nextEps[0].number) || next.first_episode;
    return first ? {season:next.number, ep:first} : undefined;
  }

  window.HomeSrc.kinopub = {
    // Какая серия идёт после rec (досмотренной) по данным Кинопаба: cb({season, ep}) или cb(null), если дальше ничего нет; cb(undefined) — не удалось узнать
    next: function (rec, cb, movie) {
      get(kinoDetailsPath(rec.item, rec.season || 0, movie), function (d) {
        var item = d && d.item;
        if (!item || !item.seasons || !item.seasons.length) return cb(undefined);
        var seasons = item.seasons.slice().sort(function (a, b) { return a.number - b.number; });
        cb(nextKinoEpisode(seasons, rec.season, rec.ep));
      }, function () { cb(undefined); });
    },
    resume: function (rec, movie, media, ok, fail, cancelToken) {
      var activity = Lampa.Activity && Lampa.Activity.active();
      var owner = window.HomeUser && window.HomeUser.owner;
      function stillNeeded() {
        var now = activity && Lampa.Activity.active();
        return !(cancelToken && cancelToken.cancelled)
          && owner === (window.HomeUser && window.HomeUser.owner)
          && (!activity || (now && now.activity === activity.activity));
      }
      get(kinoDetailsPath(rec.item, rec.season || 0, movie), function (d) {
        var item = d && d.item;
        if (!item) return fail('Кинопаб не вернул тайтл');
        var list, season = 0, idx = 0;
        if (item.seasons && item.seasons.length) {
          var seasons = item.seasons.slice().sort(function (a, b) { return a.number - b.number; });
          var target = rec.done ? nextKinoEpisode(seasons, rec.season, rec.ep) : {season:rec.season, ep:rec.ep};
          if (!target) return fail(target === null ? 'следующей серии нет' : 'серия не найдена');
          var seasonData = seasons.find(function (s) { return s.number === target.season; });
          if (!seasonData) return fail('сезон не найден');
          return withKinoSeason(item, seasonData, movie, function (loaded, selected) {
            var ep = (Array.isArray(selected.episodes) ? selected.episodes : []).find(function (e) { return e.number === target.ep; });
            if (!ep || !kinoWebUrl(loaded, selected.number, ep)) return fail('серия не найдена');
            openKinoAudio(loaded, selected.number, ep, function () { Lampa.Controller.toggle(baseCtrl()); }, false, rec.voice, rec, movie);
            ok();
          }, function () { fail('Кинопаб не загрузил сезон'); }, undefined, stillNeeded, cancelToken);
        } else {
          list = item.videos || [];
          if (rec.ep != null) list.forEach(function (v, i) { if (v.number === rec.ep) idx = i; });
        }
        if (!list[idx] || !kinoWebUrl(item, season, list[idx])) return fail('видео не найдено');
        openKinoAudio(item, season, list[idx], function () { Lampa.Controller.toggle(baseCtrl()); }, false, rec.voice, rec, movie);
        ok();
      }, function () { fail('Кинопаб не отвечает'); }, undefined, stillNeeded, undefined, cancelToken);
    }
  };

  window.__kp_open = function (kpId) { try { openItem({ kp_id: kpId }); } catch (e) {} };
  // Lampa Media Center: «Смотреть все» из ленты лаунчера — страница раздела со своей бесконечной прокруткой (kp_list подгружает следующие страницы сам)
  window.__kp_section = function (title, mode) { try { openSection(title, mode, true); } catch (e) {} };

  var pendingItemOpen;
  function openItem(card) {
    var id = card.kp_id || (card.kp && card.kp.id);
    if (!id) return;
    var prev = baseCtrl();
    var active = Lampa.Activity.active();
    var activity = active && active.activity;
    var owner = window.HomeUser && HomeUser.owner;
    if (pendingItemOpen && pendingItemOpen.id === id && pendingItemOpen.activity === activity
        && pendingItemOpen.owner === owner) return;
    if (pendingItemOpen) pendingItemOpen.finish();
    var opening = {id:id, activity:activity, owner:owner, finish:finish};
    pendingItemOpen = opening;
    var close = function () {};
    var prepTimer = typeof setTimeout === 'function' ? setTimeout(function () {
      prepTimer = null;
      if (pendingItemOpen !== opening) return;
      close = showKinoPreparation('Загружаем карточку Кинопаба…', finish, finish);
    }, 900) : null;
    if (!prepTimer) close = showKinoPreparation('Загружаем карточку Кинопаба…', finish, finish);
    function stillOpening() {
      var now = Lampa.Activity.active();
      var valid = pendingItemOpen === opening && owner === (window.HomeUser && HomeUser.owner)
        && (!activity || (now && now.activity === activity));
      if (!valid) finish();
      return valid;
    }
    function finish() {
      if (pendingItemOpen !== opening) return;
      pendingItemOpen = null;
      if (prepTimer && typeof clearTimeout === 'function') { clearTimeout(prepTimer); prepTimer = null; }
      close();
      try { if (activity && activity.loader) activity.loader(false); } catch (e) {}
    }
    var details = kinoDetailsPath(id, 0, card);
    get(details, function (d) {
      if (!stillOpening()) return;
      finish();
      var item = d && d.item;
      if (!item) { Lampa.Noty.show('Кинопаб: пустой ответ'); return; }
      showLoaded(item, card, prev);
    }, function (xhr) {
      if (!stillOpening()) return;
      finish();
      var error = xhr && xhr.responseJSON && xhr.responseJSON.error;
      if (error === 'user_banned') { Lampa.Noty.show('Кинопаб: аккаунт заблокирован'); return; }
      if (error === 'browser_login') { Lampa.Noty.show('Кинопаб: требуется вход в Chrome'); return; }
      if (error === 'chrome_catalog_rate_limited') { Lampa.Noty.show('Кинопаб: каталог временно ограничил запросы'); return; }
      if (error === 'chrome_catalog_busy') { Lampa.Noty.show('Кинопаб: каталог занят. Повторите позже'); return; }
      if (card.kp && card.kp.id && (!xhr || xhr.status === 0 || xhr.status >= 500)) {
        Lampa.Noty.show('Кинопаб: показаны сохранённые данные');
        showLoaded(card.kp, card, prev);
        return;
      }
      Lampa.Noty.show('Кинопаб: не удалось открыть карточку');
    }, 14000, stillOpening);
  }

  function showLoaded(item, card, prev) {
      if (item.seasons && item.seasons.length) {
        Lampa.Select.show({
          title: $('<span>').text(splitTitle(item.title).ru).html(),
          items: item.seasons.map(function (s) {
            var episodes = Array.isArray(s.episodes) ? s.episodes : [];
            var total = episodes.length ? episodes.length : (Number(s.episode_count) || 0);
            var w = episodes.length
              ? episodes.filter(function (e) { return epDone(item, s, e, card); }).length
              : (Number(s.watched_count) || 0);
            return { title: 'Сезон ' + s.number, subtitle: total ? 'просмотрено ' + w + ' из ' + total : '', season: s };
          }),
          onBack: function () { Lampa.Controller.toggle(prev); },
          onSelect: function (a) { withKinoSeason(item, a.season, card, function (loaded, season) { openEpisodes(loaded, season, prev, card); },
            function () { Lampa.Noty.show('Кинопаб: не удалось загрузить сезон'); }); },
          onLong: function (a) { withKinoSeason(item, a.season, card, function (loaded, season) { seasonMenu(loaded, season, prev, card); },
            function () { Lampa.Noty.show('Кинопаб: не удалось загрузить сезон'); }); }
        });
      } else if (item.videos && item.videos.length > 1) {
        Lampa.Select.show({
          title: splitTitle(item.title).ru,
          items: item.videos.map(function (v, i) { return { title: v.title || ('Часть ' + (i + 1)), idx: i }; }),
          onBack: function () { Lampa.Controller.toggle(prev); },
          onSelect: function (a) { openKinoAudio(item, 0, item.videos[a.idx], function () { showLoaded(item, card, prev); }, false, undefined, undefined, card); }
        });
      } else if (item.videos && item.videos.length) {
        openKinoAudio(item, 0, item.videos[0], function () { Lampa.Controller.toggle(prev); }, false, undefined, undefined, card);
      } else {
        Lampa.Noty.show('Кинопаб: видео не найдено');
      }
  }

  // ---------- отметки просмотра: серия и сезон (удержание «ОК» в списке) ----------
  function epLocalHash(item, season, e, card) {
    return nativeHash(item, season.number, { number: e.number, id: e.id }, season.episodes.length, card);
  }

  function epDone(item, season, e, card) {
    var tl = null, local = '';
    try {
      tl = Lampa.Timeline.view(epLocalHash(item, season, e, card));
      local = window.__home_state(tl).s;
    } catch (x) {}
    if (local === 'watched') return true;
    if (local === 'started' || (tl && tl.op === 'reset')) return false;
    if (item && item.profile_watched === true) return e.watched === 1;
    return !window.HomeUser && e.watched === 1;
  }

  // status: 1 — просмотрено, 0 — снять. Сервер kino.pub (меняем только если состояние отличается) и локальный таймлайн (метка в списке)
  function setEpisode(item, season, e, status, done, card) {
    var hash = epLocalHash(item, season, e, card);
    var tmdb = validTmdbId(card);
    var validSe = season.number >= 0 && season.number <= 999 && Number(e.number) >= 0 && Number(e.number) <= 9999;
    var tlId = (tmdb && validSe) ? 'tv-' + tmdb + '-s' + season.number + 'e' + e.number : 'tl-' + hash;
    var tlCard = (tmdb && validSe) ? tmdb + '_tv' : '';
    if (window.HomeUser && tmdb) {
      var duration = Lampa.Timeline.view(hash).duration || e.duration || 3600;
      return window.HomeEpisodeMark({ id: tlId,
        hash: hash, card: tlCard, position: status ? duration : 0,
        duration: duration, percent: status ? 100 : 0, watched_at: Date.now(), op: status ? 'completed' : 'reset' }, done);
    }
    var finish = function () {
      try {
        var tl = Lampa.Timeline.view(hash);
        if (status === 1) { tl.duration = tl.duration || e.duration || 3600; tl.time = tl.duration; tl.percent = 100; }
        else { tl.time = 0; tl.percent = 0; }
        Lampa.Timeline.update(tl);
        if (window.HomeUser) postTl([{ id: tlId, hash: hash, card: tlCard, position: tl.time || 0, duration: tl.duration || 0, percent: tl.percent || 0, watched_at: Date.now(), op: status === 1 ? 'completed' : 'reset' }]);
      } catch (x) {}
      if (done) done(true);
    };
    finish();
  }

  function episodeMenu(item, season, idx, prev, card) {
    var e = season.episodes[idx];
    var done = epDone(item, season, e, card);
    var reopen = function () {
      get(kinoDetailsPath(item.id, season.number, card), function (d) {
        var it = d.item;
        var s = (it.seasons || []).filter(function (x) { return x.number === season.number; })[0];
        if (s) openEpisodes(it, s, prev, card); else openItem(card || { kp_id: item.id });
      }, function () { Lampa.Controller.toggle(prev); });
    };
    // hide не вызывает onBack списка серий, иначе загрузка сезонов затирает это меню.
    Lampa.Select.hide();
    Lampa.Select.show({
      title: e.number + '. ' + splitTitle(e.title).ru,
      items: [{ title: 'Смотреть с начала', act: 'restart' }, { title: done ? 'Снять отметку просмотра' : 'Отметить просмотренным', act: 'toggle' }],
      onBack: reopen,
      onSelect: function (action) {
        if (action.act === 'restart') return openKinoAudio(item, season.number, e, reopen, true, undefined, undefined, card);
        setEpisode(item, season, e, done ? 0 : 1, function (confirmed) {
          if(!confirmed){Lampa.Noty.show('Отметка ожидает синхронизации');reopen();return;}
          Lampa.Noty.show(done ? 'Отметка снята' : 'Отмечено как просмотренное');
          setTimeout(reopen, 200);
        }, card);
      }
    });
  }

  function seasonMenu(item, season, prev, card) {
    var reopen = function () { setTimeout(function () { openItem(card || { kp_id: item.id }); }, 200); };
    Lampa.Select.close();
    setTimeout(function () {
      Lampa.Select.show({
        title: 'Сезон ' + season.number,
        items: [{ title: 'Отметить весь сезон просмотренным', act: 1 }, { title: 'Снять отметки со всего сезона', act: 0 }],
        onBack: reopen,
        onSelect: function (a) {
          var list = season.episodes, left = list.length, pending = false;
          if (!left) return reopen();
          Lampa.Noty.show(a.act ? 'Отмечаю сезон…' : 'Снимаю отметки…');
          list.forEach(function (e) {
            setEpisode(item, season, e, a.act, function (confirmed) { pending = pending || !confirmed; if (--left === 0) { Lampa.Noty.show(pending ? 'Часть отметок ожидает синхронизации' : 'Готово'); reopen(); } }, card);
          });
        }
      });
    }, 200);
  }

  function openEpisodes(item, season, prev, card) {
    if (item.capture_card === true && Array.isArray(item.seasons)) {
      var sortedSeasons = item.seasons.slice().sort(function (a, b) { return a.number - b.number; });
      var si = sortedSeasons.findIndex(function (s) { return s.number === season.number; });
      var nextSeason = si >= 0 ? sortedSeasons[si + 1] : null;
      if (nextSeason && !(Array.isArray(nextSeason.episodes) && nextSeason.episodes.length)) {
        withKinoSeason(item, nextSeason, card, function () {}, function () {}, 12000);
      }
    }
    var first = 0;
    season.episodes.forEach(function (e, i) { if (!first && !epDone(item, season, e, card)) first = i + 1; });
    Lampa.Select.show({
      home_episodes: true,
      title: $('<span>').text(splitTitle(item.title).ru).html() + ' · сезон ' + season.number + ' (удержание ОК — отметка)',
      items: season.episodes.map(function (e, i) {
        var w = e.watching || {};
        var local = { s: '' };
        try { local = window.__home_state(Lampa.Timeline.view(nativeHash(item, season.number, { number: e.number, id: e.id }, season.episodes.length, card))); } catch (x) {}
        var done = epDone(item, season, e, card);
        if(window.HomeUser)w={};
        var part = !done && (w.time > 60 || local.s === 'started');
        var sub = done ? 'просмотрено' : (w.time > 60 ? 'остановлено на ' + Math.round(w.time / 60) + ' мин' : (part ? 'начато' : ''));
        if (e.kp_status === 'missing') sub = sub ? sub + ' · нет на Кинопаб' : 'нет на Кинопаб';
        else if (e.kp_status === 'unverified') sub = sub ? sub + ' · не проверено' : 'не проверено';
        var mk = done ? '<span style="color:#2ecc71;font-weight:700">✓</span> ' : (part ? '<span style="color:#f9a825;font-weight:700">▶</span> ' : '');
        return { title: mk + e.number + '. ' + $('<span>').text(splitTitle(e.title).ru).html(), subtitle: sub, idx: i, selected: (first ? i === first - 1 : i === 0) };
      }),
      onBack: function () { openItem(card || { kp_id: item.id }); },
      onSelect: function (a) {
        var e = season.episodes[a.idx];
        openKinoAudio(item, season.number, e, function () { openEpisodes(item, season, prev, card); }, false, undefined, undefined, card);
      },
      onLong: function (a) { episodeMenu(item, season, a.idx, prev, card); }
    });
  }

  // ---------- действия над карточкой (долгое нажатие): «Я смотрю», закладки, просмотр ----------
  function postForm(path, data, ok, fail) {
    $.ajax({
      url: API + path, type: 'POST', data: data, dataType: 'json', timeout: 30000, headers: hdr(),
      success: ok, error: function (x) { if (fail) fail(x); }
    });
  }

  function isSerial(item) {
    return item.type !== 'movie' && item.type !== '3d' && item.type !== 'concert' && item.type !== 'documovie';
  }

  function openCardMenu(card) {
    var id = card && (card.kp_id || (card.kp && card.kp.id));
    if (!id) return;
    var prev = baseCtrl();

    get('items/' + id, function (d) {
      var item = d.item;
      var title = splitTitle(item.title).ru;
      var items = [];
      if (isSerial(item)) {
        items.push({ title: item.subscribed ? 'Убрать из «Я смотрю»' : 'Добавить в «Я смотрю»', act: 'watchlist' });
      }
      items.push({ title: 'Отметить просмотренным', act: 'seen', st: 1 });
      items.push({ title: 'Снять отметку просмотра', act: 'seen', st: 0 });

      Lampa.Select.show({
        title: title,
        items: items,
        onBack: function () { Lampa.Controller.toggle(prev); },
        onSelect: function (a) {
          if (a.act === 'watchlist') {
            var onWatchlistDone = function () {
              Lampa.Noty.show(item.subscribed ? 'Убрано из «Я смотрю»' : 'Добавлено в «Я смотрю»');
              Lampa.Controller.toggle(prev);
            };
            var onWatchlistFail = function () { Lampa.Noty.show('Кинопаб: не удалось изменить'); Lampa.Controller.toggle(prev); };
            if (!window.HomeUser) { Lampa.Noty.show('Кинопаб: требуется локальный профиль'); Lampa.Controller.toggle(prev); return; }
            var wlTmdb = validTmdbId(card);
            if (!wlTmdb) { Lampa.Noty.show('Кинопаб: карточка без TMDB'); Lampa.Controller.toggle(prev); return; }
            $.ajax({ url: BASE + '/kp/watchlist/toggle?type=' + cardMedia(card) + '&tmdb=' + wlTmdb,
              dataType: 'json', success: onWatchlistDone, error: onWatchlistFail });
          } else if (a.act === 'seen') {
            markSeen(item, a.st, prev, card);
          }
        }
      });
    }, function () { Lampa.Noty.show('Кинопаб: не удалось загрузить'); });
  }

  function markSeen(item, status, prev, card) {
    if (!window.HomeUser) {
      Lampa.Noty.show('Кинопаб: требуется локальный профиль');
      return Lampa.Controller.toggle(prev);
    }
    var tlTmdb = validTmdbId(card) || (card && card.id);
    var media = cardMedia(card);
    var rows = [];
    if (item.seasons && item.seasons.length) {
      item.seasons.forEach(function (s) {
        (s.episodes || []).forEach(function (e) {
          var already = e.watched === 1;
          if ((status === 1 && !already) || (status === 0 && already)) {
            var h = tlHash(item, s.number, e, card);
            var dur = e.duration || 3600;
            rows.push({
              id: tlTmdb ? ('tv-' + tlTmdb + '-s' + s.number + 'e' + e.number) : null,
              hash: h,
              card: tlTmdb ? (tlTmdb + '_tv') : '',
              position: status === 1 ? dur : 0,
              duration: dur,
              percent: status === 1 ? 100 : 0,
              watched_at: Date.now(),
              op: status === 1 ? 'completed' : 'reset'
            });
            try {
              var tl = Lampa.Timeline.view(h);
              tl.duration = tl.duration || dur;
              tl.time = status === 1 ? tl.duration : 0;
              tl.percent = status === 1 ? 100 : 0;
              Lampa.Timeline.update(tl);
            } catch (x) {}
          }
        });
      });
    } else if (item.videos && item.videos.length) {
      item.videos.forEach(function (v) {
        var already = v.watched === 1;
        if ((status === 1 && !already) || (status === 0 && already)) {
          var h = tlHash(item, 0, v, card);
          var dur = v.duration || 3600;
          rows.push({
            id: tlTmdb ? ('movie-' + tlTmdb) : null,
            hash: h,
            card: tlTmdb ? (tlTmdb + '_' + media) : '',
            position: status === 1 ? dur : 0,
            duration: dur,
            percent: status === 1 ? 100 : 0,
            watched_at: Date.now(),
            op: status === 1 ? 'completed' : 'reset'
          });
          try {
            var tl = Lampa.Timeline.view(h);
            tl.duration = tl.duration || dur;
            tl.time = status === 1 ? tl.duration : 0;
            tl.percent = status === 1 ? 100 : 0;
            Lampa.Timeline.update(tl);
          } catch (x) {}
        }
      });
    }
    if (!rows.length) {
      Lampa.Noty.show('Ничего менять не нужно');
      return Lampa.Controller.toggle(prev);
    }
    postTl(rows);
    Lampa.Noty.show(status ? 'Отмечено просмотренным' : 'Отметка просмотра снята');
    Lampa.Controller.toggle(prev);
  }

  // ---------- сетка раздела ----------
  function component(object) {
    var catalogSession=Date.now().toString(36)+'-'+Math.random().toString(36).slice(2);
    var comp = new Lampa.InteractionCategory(object);
    var sectionEnded=false, shown=0, pumps=0, pumping=false, busy=false, destroyed=false;
    var cards=[], focused=-1, seen=Object.create(null), nextPage=1, retryTimer=null, failures=0, built=false;
    var ageTries=0, ageTimer=null;
    var ageWait=[2000,4000,8000,8000];
    var originalDestroy=comp.destroy;
    // InteractionCategory increments page before the request and keeps its cards private.
    // Own the cursor: only a successful response advances it, appending never rebuilds the grid.
    comp.next=function(){ loadPage(); };
    comp.destroy=function(){
      destroyed=true;
      if(retryTimer!==null)clearTimeout(retryTimer);
      if(ageTimer!==null){clearTimeout(ageTimer);ageTimer=null;}
      cards=[];
      return originalDestroy.apply(comp,arguments);
    };
    var stopLogged='';
    function catLog(code, x) {
      try { if (window.AndroidJS && AndroidJS.dlog) AndroidJS.dlog('i', code, String(object.kp || ''), String(x || '').slice(0, 150)); } catch (e) {}
    }
    function sectionPage(res){
      var more=typeof res.has_more==='boolean'?res.has_more:(res.total_pages||1)>(res.page||1);
      sectionEnded=!more;
      res.results=(res.results||[]).filter(function(c){
        var id=c.id!=null?c.id:(c.kp_id!=null?'kp:'+c.kp_id:c.video_id);
        if(id==null)return true;
        var key=(c.provider||c.media_type||(c.name?'tv':'movie'))+':'+id;
        if(seen[key])return false;
        seen[key]=true;return true;
      });
      var n=res.results.length;
      shown+=n;
      if(more)res.total_pages=Math.max(res.total_pages||1,500);
      var last=n?(res.results[n-1].title||res.results[n-1].name||''):'';
      catLog('cat_page','p='+(res.page||1)+' n='+n+' shown='+shown+' more='+(more?1:0)+' end='+(sectionEnded?1:0)+' last='+String(last).slice(0,40));
      return res;
    }
    function nearEnd(){
      return shown<80||(focused>=0&&cards.length-focused<=60);
    }
    function pump(){
      if(destroyed)return;
      var why=sectionEnded?'ended':!nearEnd()?'not_near':'';
      if(why){
        if(!stopLogged||stopLogged!==why){ stopLogged=why; catLog('cat_stop', why+' shown='+shown+' pumps='+pumps); }
        return;
      }
      if(pumping||busy||retryTimer!==null||ageTimer!==null)return;
      pumping=true; pumps++;
      setTimeout(function(){ pumping=false; if(!destroyed&&!sectionEnded)comp.next(); }, 40);
    }

    function retry(){
      busy=false;failures++;
      catLog('cat_retry','page='+nextPage+' shown='+shown+' attempt='+failures);
      // Retain every displayed card and retry the SAME cursor; never turn a timeout into end-of-list.
      if(failures===1)Lampa.Noty.show('Не удалось загрузить следующую страницу. Повторяем…');
      retryTimer=setTimeout(function(){retryTimer=null;loadPage();},Math.min(15000,1000*Math.pow(2,Math.min(failures-1,4))));
    }
    function retryAge(){
      if(destroyed)return;
      if(ageTries>=ageWait.length){
        try{comp.activity.loader(false);}catch(e){}
        Lampa.Noty.show('Возраст ещё проверяется');
        return;
      }
      var wait=ageWait[ageTries++];
      ageTimer=setTimeout(function(){ageTimer=null;loadPage();},wait);
    }
    function loadPage(){
      if(destroyed||sectionEnded||busy||retryTimer!==null||ageTimer!==null)return;
      busy=true;
      var requested=nextPage;
      fetchItems(object.kp,requested,function(res){
        if(destroyed)return;
        if(res.retry_page===true){
          busy=false;failures=0;retryAge();
          return;
        }
        busy=false;failures=0;ageTries=0;
        object.page=requested;nextPage=requested+1;
        res=sectionPage(res);
        if(!built){if(res.results.length||sectionEnded){comp.build(res);built=true;}}
        else{comp.append(res,true);comp.limit();}
        pump();
      },function(){if(!destroyed)retry();},catalogSession);
    }
    comp.create=function(){this.activity.loader(true);loadPage();};

    comp.cardRender = function (obj, element, card) {
      var index=cards.length;
      cards.push(card);
      var prevFocus=card.onFocus;
      card.onFocus=function(){focused=index;if(ageTries>=ageWait.length&&nearEnd()){ageTries=0;}if(typeof prevFocus==='function')prevFocus.apply(card,arguments);pump();};
      if(element.history_card)card.onMenu=function(){rowMenu('history',card.render(),element);};
      if (element.provider === 'youtube') {
        card.onEnter = function () { if (window.__yt) window.__yt.play(element.video_id, element.title); };
        try { card.render().find('img').attr('src', element.thumb); } catch (e) {}
      } else if (element.source === 'kinopub') {
        card.onMenu = function () { openCardMenu(element); };
        card.onEnter = function () {
          var tmdb = parseInt(element.id, 10);
          if (String(element.id) === String(tmdb) && tmdb > 0) nativeOpen(element);
          else openItem(element);
        };
      } else if (element.source === 'wrestling') {
        card.onEnter = function () { if (window.__wr_open) window.__wr_open(element); };
      } else if (element && element.id) {
        card.onEnter = function () { nativeOpen(element); };
      }
    };

    return comp;
  }

  Lampa.Component.add('kp_list', component);

  function openSection(title, mode, fromShell) {
    var show=function () {
      Lampa.Activity.push({ url: '', title: title, component: 'kp_list', page: 1, kp: mode });
      // Глубина после открытия раздела. Иначе «Назад» снимает главную Lampa, которая была на экране до пуша.
      if (fromShell) { window.__mc_base = Lampa.Activity.all().length; window.__mc_ret = 2; }
    };
    if(/^collection:/.test(mode)||(window.HomeUser&&!/^fresh_|^bookmark:/.test(mode)))show();else ensureAuth(show);
  }

  // ---------- закладки ----------
  // Общий список: закладки Lampa + папки kino.pub
  var LAMPA_BOOKMARKS = [
    ['book', 'title_book'],
    ['like', 'title_like'],
    ['wath', 'title_wath'],
    ['history', 'title_history']
  ];

  function lampaCount(type) {
    try { return Lampa.Favorite.get({ type: type }).length; } catch (e) { return 0; }
  }

  function openBookmarks() {
    var prev = baseCtrl();

    function show(folders, kpState) {
      var items = LAMPA_BOOKMARKS.map(function (b) {
        var name = Lampa.Lang.translate(b[1]);
        return { title: 'Lampa · ' + name, subtitle: lampaCount(b[0]) + ' шт.', lampa: b[0], name: name };
      });
      if (kpState === 'noauth') {
        items.push({ title: 'Кинопаб · войти в аккаунт', subtitle: 'чтобы увидеть закладки kino.pub', login: true });
      } else {
        folders.forEach(function (f) {
          items.push({ title: 'Кинопаб · ' + f.title, subtitle: f.count + ' шт.', kp_folder: f.id, name: f.title });
        });
      }
      Lampa.Select.show({
        title: 'Закладки',
        items: items,
        onBack: function () { Lampa.Controller.toggle(prev); },
        onSelect: function (a) {
          if (a.lampa) {
            Lampa.Activity.push({ url: '', title: a.name, component: 'favorite', type: a.lampa, page: 1 });
          } else if (a.kp_folder) {
            Lampa.Activity.push({ url: '', title: a.name, component: 'kp_list', page: 1, kp: 'bookmark:' + a.kp_folder });
          } else if (a.login) {
            showAuth(openBookmarks);
          }
        }
      });
    }

    checkAuth(function (ok) {
      if (!ok) return show([], 'noauth');
      get('bookmarks', function (d) { show(d.items || [], 'ok'); }, function () { show([], 'ok'); });
    });
  }

  function openKinopubMenu() {
    var activity = Lampa.Activity.active(), owner = window.HomeUser && HomeUser.owner;
    function current() { return activity === Lampa.Activity.active() && owner === (window.HomeUser && HomeUser.owner); }
    $.ajax({ url: BASE + '/kp/chrome/session', dataType: 'json', timeout: 5000, cache: false,
      success: function (data) {
        if (!current()) return;
        var labels = { active: 'Сессия подтверждена', login_required: 'Кинопаб не активирован',
          unavailable: 'Кинопаб недоступен', unassigned: 'Chrome не назначен', unknown: 'Сессия требует подтверждения' };
        Lampa.Noty.show(labels[data && data.state] || labels.unavailable);
      },
      error: function (x) {
        if (!current()) return;
        if (x.status === 404) ensureAuth(openSettings);
        else Lampa.Noty.show('Кинопаб недоступен');
      }
    });
  }

  // ---------- боковое меню ----------
  var ICON = '<svg viewBox="0 0 24 24" width="24" height="24" fill="currentColor"><path d="M4 5h16v12H4z M2 19h20v2H2z M10 8l5 3-5 3z" fill-rule="evenodd"/></svg>';

  function addMenu(action, title, fn) {
    if ($('.menu .menu__list [data-action="' + action + '"]').length) return;
    var btn = $('<li class="menu__item selector" data-action="' + action + '">' +
      '<div class="menu__ico">' + ICON + '</div><div class="menu__text">' + title + '</div></li>');
    btn.on('hover:enter', fn);
    $('.menu .menu__list').eq(0).append(btn);
  }

  // Plex: пункт меню только если библиотека включена и работает
  function addPlexMenu() {
    $.ajax({
      url: BASE + '/local/status', dataType: 'json', timeout: 60000, cache: false,
      success: function (d) {
        var plex = (d.sources || []).filter(function (x) { return x.id === 'plex'; })[0];
        if (!plex || !plex.enable || plex.state !== 'ok') return;
        addMenu('plex', 'Plex', openPlexMenu);
        placeMenu();
      }
    });
  }

  function openPlexMenu() {
    var prev = baseCtrl();
    $.ajax({
      url: BASE + '/local/sections', dataType: 'json', timeout: 60000, cache: false,
      success: function (d) {
        var items = [{ title: 'Недавно добавлено', subtitle: (d.total || 0) + ' шт. · все разделы', key: '' }];
        (d.sections || []).forEach(function (sec) { items.push({ title: sec.title, subtitle: sec.count + ' шт.', key: sec.key }); });
        Lampa.Select.show({
          title: 'Plex',
          items: items,
          onBack: function () { Lampa.Controller.toggle(prev); },
          onSelect: function (a) {
            setTimeout(function () {
              Lampa.Activity.push({ url: '', title: a.key ? 'Plex · ' + a.title : 'Plex', component: 'kp_list', page: 1, kp: a.key ? 'plex:' + a.key : 'plex' });
            }, 300);
          }
        });
      },
      error: function () { Lampa.Noty.show('Plex: нет связи'); }
    });
  }

  function addMenus() {
    addMenu('kp_watching', 'Мои сериалы', function () { openSection('Мои сериалы', 'watching'); });
    addMenu('kp_watching_anime', 'Мои аниме', function () { openSection('Мои аниме', 'watching_anime'); });
    addMenu('kp_movies', 'Новые фильмы', function () { Lampa.Activity.push({ url: '', title: 'Новые фильмы', component: 'kp_list', page: 1, kp: 'new_movie' }); });
    addMenu('kp_serials', 'Новые сериалы', function () { Lampa.Activity.push({ url: '', title: 'Новые сериалы', component: 'kp_list', page: 1, kp: 'new_serial' }); });
    addMenu('kp_anime', 'Аниме', function () { Lampa.Activity.push({ url: '', title: 'Аниме', component: 'kp_list', page: 1, kp: 'anime' }); });
    addMenu('kp_ru_serials', 'Отечественные сериалы', function () { Lampa.Activity.push({ url: '', title: 'Отечественные сериалы', component: 'kp_list', page: 1, kp: 'ru_serial' }); });
    addMenu('kp_ru_movies', 'Отечественные фильмы', function () { Lampa.Activity.push({ url: '', title: 'Отечественные фильмы', component: 'kp_list', page: 1, kp: 'ru_movie' }); });
    addMenu('kp_my_movies', 'Мои фильмы', function () { Lampa.Activity.push({ url: '', title: 'Мои фильмы', component: 'kp_list', page: 1, kp: 'my_movies' }); });
    addMenu('kp_more', 'Кинопаб', openKinopubMenu);

    // Штатный пункт «История» открывает единую историю (Lampa + Кинопаб + торренты)
    var hist = $('.menu .menu__list [data-action="history"]');
    if (hist.length && !hist.data('kp_hooked')) {
      hist.data('kp_hooked', true);
      hist.off('hover:enter').on('hover:enter', function () {
        Lampa.Activity.push({ url: '', title: 'История', component: 'kp_list', page: 1, kp: 'history' });
      });
    }

    // Штатный пункт «Закладки» Lampa открывает общий список (Lampa + kino.pub)
    var fav = $('.menu .menu__list [data-action="favorite"]');
    if (fav.length && !fav.data('kp_hooked')) {
      fav.data('kp_hooked', true);
      fav.off('hover:enter').on('hover:enter', openBookmarks);
    }
  }

  // ---------- строки на главной ----------
  // Долгое удержание на карточке строки: убрать из «Продолжить просмотр» / «Я смотрю»
  function rowMenu(mode, target, card) {
    if (!card || !card.id) return;
    if(mode==='history'&&card.history_card){
      var controller=baseCtrl();
      Lampa.Select.show({title:card.title||card.name,items:[{title:'Убрать из истории'}],
        onBack:function(){Lampa.Controller.toggle(controller);},onSelect:function(){
          $.ajax({url:BASE+'/home/history/hide',type:'POST',contentType:'application/json',dataType:'json',data:JSON.stringify({card:card.history_card}),
            success:function(){Lampa.Noty.show('Убрано из истории');Lampa.Controller.toggle(controller);try{Lampa.Activity.active().activity.refresh();}catch(e){}},
            error:function(){Lampa.Noty.show('Не удалось изменить историю');Lampa.Controller.toggle(controller);}});
        }});return;
    }
    var media = (card.name || card.original_name || card.number_of_seasons) ? 'tv' : 'movie';
    var prev = baseCtrl();
    var title = mode === 'continue' ? 'Убрать из «Продолжить просмотр»' : (mode === 'my_movies' ? 'Убрать из «Мои фильмы»' : (mode === 'watching_anime' ? 'Убрать из «Мои аниме»' : 'Убрать из «Мои сериалы»'));
    Lampa.Select.show({
      title: card.title || card.name || 'Действия',
      items: [{ title: title, act: 'remove' }, { title: 'Открыть карточку', act: 'open' }],
      onBack: function () { Lampa.Controller.toggle(prev); },
      onSelect: function (a) {
        setTimeout(function () {
          if (a.act === 'open') { if (card.source === 'kinopub') openItem(card); else nativeOpen(card); return; }
          var url = mode === 'continue'
            ? BASE + '/kp/continue/hide?type=' + media + '&tmdb=' + card.id
            : BASE + '/kp/watching/remove?type=' + media + '&tmdb=' + card.id;
          $.ajax({
            url: url, dataType: 'json', timeout: 40000, cache: false, headers: hdr(),
            success: function () {
              $(target).closest('.card').remove();
              if (mode === 'continue') { try { Lampa.Favorite.remove('history', card); } catch (e) {} }   // значок воспроизведения на постере
              Lampa.Noty.show('Убрано');
              Lampa.Controller.toggle(prev);
            },
            error: function () { Lampa.Noty.show('Не удалось убрать'); Lampa.Controller.toggle(prev); }
          });
        }, 300);
      }
    });
  }

  function isPersonalRowMode(mode) {
    return mode === 'continue' || mode === 'history' || mode === 'watching' || mode === 'watching_anime' ||
      mode === 'watching_cartoons' || mode === 'my_movies' || mode === 'my_cartoons';
  }

  function addRow(name, title, mode, index, noAuth) {
    if(window.HomeUser){var rule=(HomeUser.owner.profile.rows||{})[mode];if(rule){if(rule.enabled===false)return;}}

    Lampa.ContentRows.add({
      name: name,
      title: title,
      index: index,
      screen: ['main'],
      call: function () {
        if (!noAuth && authState === false) return;
        var rowFn = function (callback) {
          // в «Продолжить просмотр» — начатые выпуски Wrestling, в «Мои сериалы» — сериал Wrestling (их позиции хранит таймлайн Lampa)
          var wr = [];
          var step = function (res) {
            var results = wr.concat(res.results || []);
            if (!results.length) return callback({ results: [] });
            var ev = {
                onEnter: function (target, card) {
                  if (card && card.provider==='youtube') {if(window.__yt)window.__yt.play(card.video_id,card.title);}
                  else if (card && card.source === 'wrestling') { if (window.__wr_open) window.__wr_open(card); }
                  else if (card && card.source === 'kinopub') openItem(card);
                  else if (card) nativeOpen(card);
                }
            };
            if (mode === 'history' || mode === 'continue' || mode === 'watching' || mode === 'watching_anime' || mode === 'my_movies') ev.onMenu = function (target, card) { if (card && card.source === 'wrestling') { if (window.__wr_menu) window.__wr_menu(card); return; } rowMenu(mode, target, card); };
            callback({ results: results, title: title, nomore: true, card_events: ev });
          };
          var rowTimeout = isPersonalRowMode(mode) ? 10000 : 22000;
          var go = function () { fetchItems(mode, 1, step, function () { step({ results: [] }); }, null, { strip: 24, timeout: rowTimeout }); };
          // начатые выпуски Wrestling в «Продолжить просмотр» не показываем: там только фильмы, а сериал Wrestling живёт в «Мои сериалы»
          if (mode === 'continue') go();
          else if (mode === 'watching' && window.__wr_watching) window.__wr_watching(function (cards) { wr = cards || []; go(); });
          else go();
        };
        rowFn.__home_own_row = true;
        return rowFn;
      }
    });
  }

  // Порядок бокового меню: Главная → Мои сериалы → Новые фильмы → Новые сериалы → Мои аниме → Аниме → Отечественные сериалы → Отечественные фильмы → Мои фильмы → Рестлинг → остальное
  function placeMenu() {
    var list = $('.menu .menu__list').eq(0);
    var anchor = list.find('[data-action="main"]').first();
    if (!anchor.length) return;
    // «Телевидение» — самая верхняя строка меню
    var tvItem = list.find('[data-action="livetv"]').first();
    if (tvItem.length && list.children().first()[0] !== tvItem[0]) list.prepend(tvItem);
    ['kp_watching', 'kp_movies', 'kp_serials', 'kp_watching_anime', 'kp_anime', 'kp_ru_serials', 'kp_ru_movies', 'kp_my_movies', 'wrestling', 'plex', 'livetv_cfg', 'yamusic', 'youtube', 'apps'].forEach(function (a) {
      var el = list.find('[data-action="' + a + '"]').first();
      if (!el.length) return;
      if (anchor.next()[0] !== el[0]) el.insertAfter(anchor);
      anchor = el;
      if (a === 'apps') {
        // закреплённые программы — сразу под пунктом «Приложения»
        list.find('[data-action^="app_"]').each(function () {
          if (anchor.next()[0] !== this) $(this).insertAfter(anchor);
          anchor = $(this);
        });
      }
    });
  }

  // Media Center: из настроек Lampa убираем разделы, которые задаются на сервере и не меняются на устройстве
  function trimSettings() {
    try {
      if (!(window.AndroidJS && typeof AndroidJS.mcDeviceId === 'function' && AndroidJS.mcDeviceId())) return;
      var folders = ['account', 'parser', 'tmdb', 'plugins', 'parental_control', 'shots', 'remote_configuration'];
      var params = ['protocol', 'request_caching'];
      var apply = function (root) {
        var r = $(root || '.settings');
        folders.forEach(function (c) { r.find('.settings-folder[data-component="' + c + '"]').remove(); });
        params.forEach(function (n) { r.find('.settings-param[data-name="' + n + '"]').remove(); });
      };
      var settingsMo = null, settingsT = null;
      function detachSettingsMo() {
        if (settingsT) { clearTimeout(settingsT); settingsT = null; }
        if (settingsMo) { try { settingsMo.disconnect(); } catch (e) {} settingsMo = null; }
      }
      function attachSettingsMo(rootNode) {
        detachSettingsMo();
        if (!rootNode || typeof MutationObserver === 'undefined') return;
        settingsMo = new MutationObserver(function () {
          if (settingsT) return;
          settingsT = setTimeout(function () {
            settingsT = null;
            if (!document.body.contains(rootNode)) { detachSettingsMo(); return; }
            apply(rootNode);
          }, 80);
        });
        settingsMo.observe(rootNode, { childList: true, subtree: true });
      }
      Lampa.Settings.listener.follow('open', function (e) {
        var rootNode = (e && e.body && e.body[0]) ? e.body[0] : (document.querySelector ? document.querySelector('.settings') : null);
        apply(rootNode);
        setTimeout(function () { apply(rootNode); }, 100);
        setTimeout(function () { apply(rootNode); }, 350);
        attachSettingsMo(rootNode);
      });
      Lampa.Settings.listener.follow('close', detachSettingsMo);
    } catch (e) {}
  }

  // Любой переход на страницу карточки нашего источника открывает kino.pub, а не TMDB-страницу Lampa
  // Если приложение открыто сразу с карточки (канал на главном экране, ссылка), в стеке экранов нет главной,
  // и «Назад» сразу предлагает выйти. Подкладываем главную под карточку.
  function hasMain() {
    try { return Lampa.Activity.all().some(function (a) { return a.component === 'main'; }); } catch (e) { return true; }
  }

  function mainParams() {
    var src = Lampa.Storage.field('source');
    return { url: '', title: Lampa.Lang.translate('title_main') + ' - ' + String(src || 'tmdb').toUpperCase(), component: 'main', source: src, page: 1 };
  }

  function dropStaleBottom() {
    try {
      var arr = Lampa.Activity.all();
      if (arr.length >= 3 && arr[0].component === 'full' && arr[1].component === 'main') {
        var old = arr.shift();
        try { old.activity.destroy(); } catch (e) {}
      }
    } catch (e) {}
  }

  function fixStack() {
    try {
      var arr = Lampa.Activity.all();
      if (arr.length === 1 && arr[0].component === 'full') Lampa.Activity.push(Lampa.Activity.extractObject(arr[0]));
    } catch (e) {}
  }

  function hookActivity() {
    if (Lampa.Activity.__kp_hooked) return;
    Lampa.Activity.__kp_hooked = true;
    var orig = Lampa.Activity.push;
    Lampa.Activity.push = function (obj) {
      try {
        if (obj && obj.component === 'full') {
          var c = obj.card || {};
          var cid = c.id || obj.id;
          var tmdb = parseInt(cid, 10);
          var movieCard = String(cid) === String(tmdb) && tmdb > 0 && !(c.name || obj.method === 'tv');
          if ((obj.source === 'kinopub' || c.source === 'kinopub') && !movieCard) {
            openItem(c.kp_id ? c : { kp_id: parseInt(String(cid).replace('kp', ''), 10) });
            return;
          }
        }
      } catch (e) {}
      try {
        if (obj && obj.component === 'full' && !hasMain()) {
          orig.call(this, mainParams());
          var r = orig.apply(this, arguments);
          setTimeout(dropStaleBottom, 800);
          return r;
        }
      } catch (e) {}
      return orig.apply(this, arguments);
    };
  }

  // Строки главной строятся один раз при открытии, и пока интерфейс открыт, новое (карточки, приложения, выпуски) не появляется.
  // Обновляем главную: при возвращении в приложение, при возврате на главную с других экранов (если данным больше 2 минут)
  // и в простое раз в 5 минут. Не трогаем, пока открыто меню/настройки/плеер или недавно нажимали кнопки.
  function hookAutoRefresh() {
    if (window.__kp_autorefresh) return;
    window.__kp_autorefresh = true;
    var builtAt = Date.now(), lastKey = Date.now(), hiddenAt = 0;
    document.addEventListener('keydown', function () { lastKey = Date.now(); }, true);

    function onMain() {
      try {
        var a = Lampa.Activity.active();
        if (!a || a.component !== 'main') return false;
        var c = Lampa.Controller.enabled().name;
        if (c !== 'items_line' && c !== 'content' && c !== 'head' && c !== 'menu') return false;
        // шаблоны .selectbox и .settings всегда есть в DOM, поэтому состояние берём у самой Lampa
        if (Lampa.Select.opened && Lampa.Select.opened()) return false;
        if (Lampa.Player.opened && Lampa.Player.opened()) return false;
        if (document.querySelector('.modal')) return false;
        var bc = document.body.classList;
        if (bc.contains('settings--open') || bc.contains('search--open')) return false;
        return true;
      } catch (e) { return false; }
    }

    function refreshMain(why) {
      if (!onMain()) return;
      builtAt = Date.now();
      try { Lampa.Activity.refresh(); } catch (e) {}
    }

    Lampa.Listener.follow('activity', function (e) {
      if (!e || e.component !== 'main') return;
      if (e.type === 'create') builtAt = Date.now();
      else if (e.type === 'start' && Date.now() - builtAt > 120000) setTimeout(function () { refreshMain('start'); }, 400);
    });

    document.addEventListener('visibilitychange', function () {
      if (document.hidden) { hiddenAt = Date.now(); return; }
      if (hiddenAt && Date.now() - hiddenAt > 30000 && Date.now() - builtAt > 60000) setTimeout(function () { refreshMain('visible'); }, 800);
    });

    setInterval(function () {
      if (Date.now() - builtAt > 5 * 60000 && Date.now() - lastKey > 60000) refreshMain('idle');
    }, 30000);
  }

  // Запоминаем экземпляр hls.js, который создаёт плеер Lampa: нужен, чтобы вернуть автоматический выбор качества
  function hookHls() {
    if (!window.Hls || window.Hls.__kp_hooked) return;
    var Orig = window.Hls;
    var P = new Proxy(Orig, {
      construct: function (target, args) {
        var inst = new (Function.prototype.bind.apply(target, [null].concat(args)))();
        window.__kp_hls = inst;
        try {
          inst.on(Orig.Events.MANIFEST_PARSED, function () {
            if (inst.levels && inst.levels.length > 1) inst.currentLevel = inst.levels.length - 1;
          });
        } catch (e) {}
        return inst;
      }
    });
    P.__kp_hooked = true;
    window.Hls = P;
  }

  // В меню качества плеера (уровни hls.js) добавляем «Авто»
  function hookQualityMenu() {
    if (Lampa.Select.__kp_hooked) return;
    Lampa.Select.__kp_hooked = true;
    var orig = Lampa.Select.show;
    Lampa.Select.show = function (params) {
      try {
        var items = params && params.items;
        var isLevels = window.__kp_hls && Array.isArray(items) && items.length && typeof items[0].bitrate !== 'undefined' && typeof items[0].height !== 'undefined';
        if (isLevels) {
          var back = Lampa.Controller.enabled().name;
          var hls = window.__kp_hls;
          var autoItem = { title: 'Авто', kp_auto: true, selected: !!hls.autoLevelEnabled };
          if (autoItem.selected) items.forEach(function (i) { i.selected = false; });
          var onSelect = params.onSelect;
          params = $.extend({}, params, {
            items: [autoItem].concat(items),
            onSelect: function (a) {
              if (a && a.kp_auto) {
                hls.currentLevel = -1;
                items.forEach(function (i) { i.selected = false; });
                $('.player-panel__quality').text('AUTO');
                Lampa.Controller.toggle(back);
              } else if (onSelect) onSelect(a);
            }
          });
        }
      } catch (e) {}
      return orig.call(this, params);
    };
  }

  // ---------- страница карточки: кнопка «Кинопаб» рядом с торрентами ----------
  var lookupCache = new Map();
  var lookupRequests = new Map();
  var lookupOwner;
  var lookupCardGeneration = 0;
  var lastWarmAt = 0;

  function warmKp() {
    if (kpInactive) return;
    var now = Date.now();
    if (now - lastWarmAt < 15000) return;
    lastWarmAt = now;
    try {
      $.ajax({
        url: BASE + '/kp/playback/warm',
        type: 'POST',
        dataType: 'json',
        timeout: 3000,
        cache: false,
        headers: hdr(),
        error: function () {}
      });
    } catch (e) {}
  }

  function lookupKp(media, tmdbId, cb, poll) {
    var owner = window.HomeUser && HomeUser.owner;
    if (lookupOwner !== owner) {
      lookupOwner = owner;
      lookupCache.clear();
      lookupRequests.clear();
    }
    var headers = hdr();
    var key = (headers['X-KP-Profile'] || '') + ':' + media + ':' + tmdbId;
    var cached = lookupCache.get(key);
    if (cached && cached.until > Date.now()) return cb(cached.kp, cached.pending, cached.checking);
    var waiters = lookupRequests.get(key);
    if (waiters) { waiters.push(cb); return; }
    waiters = [cb];
    lookupRequests.set(key, waiters);
    function finish(kp, pending, checking, episodesChecking) {
      if (lookupRequests.get(key) !== waiters) return;
      lookupRequests.delete(key);
      if (owner !== (window.HomeUser && HomeUser.owner)) return;
      if (!pending) {
        lookupCache.set(key, { kp: kp, until: Date.now() + (kp ? 10 * 60000 : 60000) });
        if (kp) {
          try {
            if (typeof hasCache !== 'undefined') {
              hasCache[media + ':' + tmdbId] = { kp: kp, t: Date.now() };
              if (typeof saveHasCache === 'function') saveHasCache();
            }
            if (typeof document !== 'undefined' && typeof addBadge === 'function') {
              var cards = document.querySelectorAll('.card');
              for (var ci = 0; ci < cards.length; ci++) {
                var cd = cards[ci].card_data;
                if (!cd || String(cd.id) !== String(tmdbId)) continue;
                var cm = cd.name || cd.original_name ? 'tv' : 'movie';
                if (cm === media) setBadgeText(cards[ci], formatSourceBadge(cd, kp), true);
              }
            }
          } catch (e) {}
        }
      } else {
        kp = kp || (cached && cached.kp) || 0;
        lookupCache.set(key, { kp: kp, pending: true, checking: checking,
          until: Date.now() + (checking ? 3500 : 15000) });
      }
      if (lookupCache.size > 128) lookupCache.delete(lookupCache.keys().next().value);
      waiters.forEach(function (done) {
        if (episodesChecking) done(kp, pending, checking, true);
        else done(kp, pending, checking);
      });
    }
    $.ajax({
      url: BASE + '/kp/lookup?type=' + media + '&tmdb=' + tmdbId + '&discover=true' + (poll ? '&poll=true' : ''),
      dataType: 'json', timeout: 10000, cache: false, headers: headers,
      success: function (d) {
        if (d && d.inactive) { kpInactive = true; window.__kp_inactive = true; }
        finish(d && d.kp || 0, !d || d.pending !== false, d && d.checking ? true : undefined, d && d.episodes_checking ? true : undefined);
      },
      error: function () { finish(0, true); }
    });
  }

  function pad2(n) { return (n < 10 ? '0' : '') + n; }

  function fmtLeft(sec) {
    var h = Math.floor(sec / 3600), m = Math.round((sec % 3600) / 60);
    if (m === 60) { h++; m = 0; }
    return (h ? h + ' ч ' : '') + m + ' мин';
  }

  // Недосмотренное: «Серия 3 · осталось 42 мин · закончится в 21:17» (данные общие для торрентов, Кинопаба и онлайна)
  function showProgress(render, media, tmdb) {
    $.ajax({
      url: BASE + '/kp/progress?type=' + media + '&tmdb=' + tmdb, dataType: 'json', timeout: 20000, cache: false,
      success: function (d) {
        var p = d && d.progress;
        if (!p || render.find('.kp-progress').length) return;
        var end = new Date(Date.now() + p.remaining * 1000);
        var what = (media === 'tv' && p.season) ? 'S' + p.season + 'E' + p.episode + ' · ' : '';
        var el = $('<div class="kp-progress" style="margin:.6em 0 .2em;font-size:1.15em;opacity:.9">' +
          '▶ ' + what + 'осталось ' + fmtLeft(p.remaining) + ' · закончится в ' + pad2(end.getHours()) + ':' + pad2(end.getMinutes()) + '</div>');
        var anchor = render.find('.full-start__buttons, .full-start-new__buttons').first();
        if (anchor.length) anchor.before(el); else render.find('.full-start__body, .full-start-new__body').first().append(el);
      }
    });
  }

  // ---------- «Я смотрю» в меню долгого нажатия на постере (для любого тайтла, не только из kino.pub) ----------
  var wlState = {};

  // название личного списка: сериалы — «Мои сериалы» (kino.pub «Я смотрю» + наши), фильмы — «Мои фильмы» (то, что собираемся посмотреть)
  function wlName(media,anime,card){var kind=card&&card.home_kind;if(kind==='cartoon_movie')return 'Мои мультфильмы';if(kind==='cartoon_series')return 'Мои мультсериалы';if(kind&&kind.indexOf('anime_')===0)return 'Мои аниме';return media==='tv'?(anime?'Мои аниме':'Мои сериалы'):'Мои фильмы';}

  function cardMedia(d) { return (d.name || d.original_name || d.first_air_date) ? 'tv' : 'movie'; }
  // аниме-карточка (жанр «мультфильм» + япония): личный список для неё называется «Мои аниме»
  function isAnimeCard(d) {
    if (d.home_kind) return d.home_kind.indexOf('anime_') === 0;
    try {
      var g = d.genre_ids || (d.genres || []).map(function (x) { return x.id; });
      if (!g || g.indexOf(16) < 0) return false;
      var oc = d.origin_country || [];
      return d.original_language === 'ja' || oc.indexOf('JP') >= 0;
    } catch (e) { return false; }
  }

  function toggleWatch(d) {
    var media = cardMedia(d), id = parseInt(d.id, 10);
    // желаемое состояние фиксируем при нажатии (по известному на экране) и повторяем его же при сбое — не переключаем заново
    var want = wlState[media + id] === true ? 0 : (wlState[media + id] === false ? 1 : null);
    var send = function (retry) {
      $.ajax({
        url: BASE + '/kp/watchlist/toggle?type=' + media + '&tmdb=' + id + (want === null ? '' : '&on=' + want), dataType: 'json', timeout: 40000, cache: false, headers: hdr(),
        success: function (r) {
          wlState[media + id] = !!r.on;
          Lampa.Noty.show(r.on ? 'Добавлено в «' + wlName(media,isAnimeCard(d),d) + '»' + (r.kino ? ' (и в kino.pub)' : '') : 'Убрано из «' + wlName(media,isAnimeCard(d),d) + '»');
        },
        error: function () {
          if (retry && want !== null) return send(false);
          Lampa.Noty.show('Не удалось изменить «' + wlName(media,isAnimeCard(d),d) + '»');
        }
      });
    };
    send(true);
  }

  function hookCardMenu() {
    try {
      if (window.__kp_card_menu) return;
      window.__kp_card_menu = true;
      var lastLong = null;
      // запоминаем карточку, на которой удерживали кнопку
      document.addEventListener('hover:long', function (e) {
        try {
          var el = e.target && e.target.closest ? e.target.closest('.card') : null;
          lastLong = el && el.card_data ? el.card_data : null;
        } catch (x) { lastLong = null; }
      }, true);

      var origShow = Lampa.Select.show;
      Lampa.Select.show = function (p) {
        try {
          var d = lastLong;
          // меню действий карточки: у его пунктов есть поле where (закладки/избранное)
          if (d && p && p.items && p.items.some(function (i) { return i && i.where; })
              && String(d.id) === String(parseInt(d.id, 10)) && String(d.source || 'tmdb') === 'tmdb') {
            var prevCtrl = Lampa.Controller.enabled().name;
            var on = wlState[cardMedia(d) + d.id];
            var wn = wlName(cardMedia(d),isAnimeCard(d),d);
            p.items.unshift({ title: on ? wn + ' ✓ — убрать' : 'Добавить в «' + wn + '»', kpwatch: true });
            var os = p.onSelect;
            p.onSelect = function (a) {
              if (a && a.kpwatch) {
                toggleWatch(d);
                try { Lampa.Select.close(); } catch (x) {}
                try { Lampa.Controller.toggle(prevCtrl); } catch (x) {}
                return;
              }
              return os ? os.apply(this, arguments) : undefined;
            };
            lastLong = null;
          }
        } catch (x) {}
        return origShow.apply(this, arguments);
      };
    } catch (e) {}
  }

  function hookFullPage() {
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.data || !e.data.movie) return;
      var movie = e.data.movie;
      var media = (e.object && e.object.method) || (movie.name ? 'tv' : 'movie');
      if (!movie.id || isNaN(parseInt(movie.id, 10)) || String(movie.id).indexOf('wr-') === 0) return;
      showProgress(e.object.activity.render(), media, movie.id);

      // «Я смотрю»: список общий (kino.pub + свои отметки), отмечать можно любой тайтл
      $.ajax({
        url: BASE + '/kp/watchlist/state?type=' + media + '&tmdb=' + movie.id, dataType: 'json', timeout: 40000, cache: false, headers: hdr(),
        success: function (st) {
          if(st.kind)movie.home_kind=st.kind;
          var render = e.object.activity.render();
          if (render.find('.view--watchlist').length) return;
          var on = !!st.on;
          var wb = $('<div class="full-start__button selector view--watchlist"><svg viewBox="0 0 24 24" width="24" height="24" fill="currentColor"><path d="M12 5C7 5 2.7 8.1 1 12c1.7 3.9 6 7 11 7s9.3-3.1 11-7c-1.7-3.9-6-7-11-7zm0 11.5A4.5 4.5 0 1 1 12 7.5a4.5 4.5 0 0 1 0 9zm0-7a2.5 2.5 0 1 0 0 5 2.5 2.5 0 0 0 0-5z"/></svg><span></span></div>');
          var label = function () {
            wb.find('span').text(on ? wlName(media,isAnimeCard(movie),movie) + ' ✓' : 'В «' + wlName(media,isAnimeCard(movie),movie) + '»');
            wb.toggleClass('wl-on', on);
            render.find('.view--watchlist-menu span').text(on ? wlName(media,isAnimeCard(movie),movie) + ' ✓' : 'В «' + wlName(media,isAnimeCard(movie),movie) + '»');
            wb.attr('title', on ? wlName(media,isAnimeCard(movie),movie) + ' — убрать' : 'Добавить в «' + wlName(media,isAnimeCard(movie),movie) + '»');
            wlState[media + movie.id] = on;
          };
          label();
          wb.on('hover:enter', function () {
            setTimeout(function () {
              var want = on ? 0 : 1;          // желаемое состояние фиксируется при нажатии; повтор после сбоя отправляет то же самое
              var send = function (retry) {
                $.ajax({
                  url: BASE + '/kp/watchlist/toggle?type=' + media + '&tmdb=' + movie.id + '&on=' + want, dataType: 'json', timeout: 40000, cache: false, headers: hdr(),
                  success: function (r) {
                    on = !!r.on; label();
                    Lampa.Noty.show(on ? 'Добавлено в «' + wlName(media) + '»' + (r.kino ? ' (и в kino.pub)' : '') : 'Убрано из «' + wlName(media) + '»');
                  },
                  error: function () {
                    if (retry) return send(false);
                    Lampa.Noty.show('Не удалось изменить «' + wlName(media) + '»');
                  }
                });
              };
              send(true);
            }, 350);
          });
          var anchor = render.find('.view--torrent').first();
          var opt = render.find('.full-start-new__buttons .button--options').first();
          if (opt.length) opt.before(wb);
          else if (anchor.length) anchor.after(wb); else render.find('.full-start__buttons, .buttons--container').first().append(wb);
          // Lampa собирает кнопки для пульта один раз при открытии карточки: добавляем нашу в этот список сразу,
          // иначе фокус «перепрыгивает» через неё, пока не закроют какое-нибудь меню
          try { Lampa.Controller.collectionAppend(wb); } catch (x) {}
          // копия в скрытом контейнере: её показывает меню кнопки «Смотреть»
          try {
            var cont = render.find('.buttons--container').first();
            if (cont.length && !cont.find('.view--watchlist-menu').length) {
              var wm = wb.clone(false).removeClass('view--watchlist').addClass('view--watchlist-menu');
              wm.on('hover:enter', function () { wb.trigger('hover:enter'); });
              cont.append(wm);
              setTimeout(function () { try { cont.append(wm); } catch (x2) {} }, 2500);   // «В Мои фильмы» — в самом низу меню «Источник»
            }
          } catch (x) {}
        }
      });

      // Локальная библиотека (Plex): если тайтл есть — кнопка «Локально»
      lookupLocal(media, movie.id, function (found) {
        if (!found) return;
        var render = e.object.activity.render();
        if (render.find('.view--local').length) return;
        var lb = $('<div class="full-start__button selector view--local">' +
          '<svg viewBox="0 0 24 24" width="24" height="24" fill="currentColor"><path d="M4 4h16v12H4zM8 20h8v-2H8z"/></svg><span>Локально</span></div>');
        lb.on('hover:enter', function () { setTimeout(function () { openLocal($.extend({}, movie), media, found); }, 350); });
        var anchor = render.find('.view--kinopub').first();
        if (!anchor.length) anchor = render.find('.view--torrent').first();
        if (anchor.length) anchor.after(lb); else render.find('.full-start__buttons, .buttons--container').first().append(lb);
      });

      var kpRender = e.object.activity.render();
      var kpGeneration = ++lookupCardGeneration;
      var kpActivity = e.object.activity;
      var kpProfile = hdr()['X-KP-Profile'];
      var kpOwner = window.HomeUser && HomeUser.owner;
      function currentKinoCard() {
        var active = Lampa.Activity.active();
        return lookupCardGeneration === kpGeneration && kpOwner === (window.HomeUser && HomeUser.owner) &&
          hdr()['X-KP-Profile'] === kpProfile &&
          active && active.activity === kpActivity;
      }
      var kpStatus = kpRender.find('.home-kp-lookup-status').first();
      if (!kpStatus.length) {
        kpStatus = $('<div class="home-kp-lookup-status" role="status"></div>');
        kpRender.find('.full-start__buttons, .full-start-new__buttons').first().after(kpStatus);
      }
      if (kpInactive) {
        kpStatus.remove();
        return;
      }
      kpStatus.text('Кинопаб: проверка доступности…');
      var kpPolls = 0;
      var kpMetaRefreshed = false;
      var kpWarmed = false;
      function showKinoLookup(kp, pending, checking, episodesChecking) {
        if (!currentKinoCard()) return;
        if (checking && kpPolls < 5) {
          kpPolls++;
          setTimeout(function () {
            if (currentKinoCard()) lookupKp(media, movie.id, showKinoLookup, true);
          }, 4000);
          return;
        }
        if (pending) kpStatus.text('Кинопаб: доступность пока не проверена');
        else if (episodesChecking && kp) {
          kpStatus.text('Кинопаб: проверка серий…');
          setTimeout(function () { if (currentKinoCard()) kpStatus.remove(); }, 16000);
        }
        else kpStatus.remove();
        if (!kp) return;
        if (!kpWarmed) {
          kpWarmed = true;
          warmKp();
        }
        var render = kpRender;
        if (!render.find('.view--kinopub').length) {
          var known = window.HomeKpQuality && window.HomeKpQuality[media + ':' + movie.id + ':kinopub'];
          var caption = known === undefined ? 'Кинопаб' : (known ? 'Кинопаб · ' + known : 'Кинопаб · качество не указано');
          var btn = $('<div class="full-start__button selector view--kinopub">' +
            '<svg viewBox="0 0 24 24" width="24" height="24" fill="currentColor"><path d="M8 5v14l11-7z"/></svg>' +
            '<span></span></div>');
          btn.find('span').text(caption);
          btn.on('hover:enter', function () { setTimeout(function () { if (currentKinoCard()) openItem($.extend({}, movie, { kp_id: kp })); }, 350); });
          btn.on('hover:long', function () { setTimeout(function () { if (currentKinoCard()) openCardMenu($.extend({}, movie, { kp_id: kp })); }, 350); });
          var after = render.find('.view--torrent').first();
          if (after.length) after.after(btn); else render.find('.full-start__buttons, .buttons--container').first().append(btn);
          try { Lampa.Controller.collectionAppend(btn); } catch (x) {}
        }
        if (kp > 0 && !kpMetaRefreshed && (kpPolls > 0 || !window.HomeKpQuality || !window.HomeKpQuality[media + ':' + movie.id + ':kinopub'])) {
          kpMetaRefreshed = true;
          if (typeof window.HomeKpRefreshCardMeta === 'function') window.HomeKpRefreshCardMeta(media, movie.id);
        }
      }
      if (!kpInactive) lookupKp(media, movie.id, showKinoLookup);
    });
  }

  // ---------- каналы на главном экране Android TV (приложение «Lampa Home», AndroidJS.publishPluginChannel) ----------
  function channelsSupported() {
    return typeof AndroidJS !== 'undefined' && typeof AndroidJS.publishPluginChannel === 'function';
  }

  function toChannelItem(c) {
    var tmdb = validTmdbId(c);
    if (!tmdb) return null;
    var title = c.title || c.name;
    if (!title) return null;
    var tv = c.media_type ? c.media_type === 'tv' : !!(c.name || c.original_name);
    var it = { id: String(c.id), source: 'tmdb', type: tv ? 'tv' : 'movie', name: title, title: title };
    if (c.original_title || c.original_name) { it.original_title = c.original_title || c.original_name; }
    if (c.poster_path) it.poster_path = c.poster_path;
    if (c.backdrop_path) it.backdrop_path = c.backdrop_path;
    if (c.overview) it.overview = String(c.overview).slice(0, 400);
    var va = Number(c.vote_average);
    if (isFinite(va) && va >= 0 && va <= 10) it.vote_average = va;
    if (c.release_date) it.release_date = String(c.release_date);
    if (c.first_air_date) it.first_air_date = String(c.first_air_date);
    return it;
  }

  var CHANNELS = [
    { id: 'kp-continue', title: 'Продолжить просмотр', mode: 'continue', needAuth: false },
    { id: 'kp-watching', title: 'Мои сериалы', mode: 'watching', needAuth: true },
    { id: 'new-movies', title: 'Новые фильмы', mode: 'new_movie', needAuth: false },
    { id: 'new-serials', title: 'Новые сериалы', mode: 'new_serial', needAuth: false }
  ];

  function clearChannel(id) {
    try { if (typeof AndroidJS.clearPluginChannel === 'function') AndroidJS.clearPluginChannel(id); } catch (e) {}
  }

  function publishChannels() {
    if (!channelsSupported()) return;
    clearChannel('kp-movies');
    clearChannel('kp-serials');
    checkAuth(function (authorized) {
      CHANNELS.forEach(function (ch) {
        if (ch.needAuth && !authorized) return;
        fetchItems(ch.mode, 1, function (res) {
          var cards = res.results;
          // «Мои сериалы» — только где есть новые (непросмотренные) серии
          if (ch.mode === 'watching') cards = cards.filter(function (c) { return c.kp_new > 0; });
          var items = cards.map(toChannelItem).filter(Boolean).slice(0, 20);
          if (!items.length) { if (ch.mode === 'watching' || ch.mode === 'continue') clearChannel(ch.id); return; }
          try { AndroidJS.publishPluginChannel(JSON.stringify({ id: ch.id, title: ch.title, items: items })); } catch (e) {}
        }, function () {});
      });
    });
  }

  function scheduleChannels() {
    if (!channelsSupported()) return;
    setTimeout(publishChannels, 9000);
    setInterval(publishChannels, 30 * 60 * 1000);
  }

  // ---------- локальная библиотека (Plex): кнопка «Локально» на странице карточки ----------
  var localCache = {};
  var localCfgCache = null;

  function lookupLocal(media, tmdbId, cb) {
    var key = media + ':' + tmdbId;
    if (localCache[key] !== undefined) return cb(localCache[key]);
    $.ajax({
      url: BASE + '/local/lookup?type=' + media + '&tmdb=' + tmdbId, dataType: 'json', timeout: 60000, cache: false,
      success: function (d) { localCache[key] = d && d.found ? d : null; cb(localCache[key]); },
      error: function () { cb(null); }
    });
  }

  function localPlayback(cb) {
    if (localCfgCache) return cb(localCfgCache);
    $.ajax({
      url: BASE + '/local/config', dataType: 'json', timeout: 20000, cache: false,
      success: function (d) {
        var plex = (d.sources || []).filter(function (s) { return s.id === 'plex'; })[0] || {};
        localCfgCache = { playback: plex.playback || 'file' };
        cb(localCfgCache);
      },
      error: function () { cb({ playback: 'file' }); }
    });
  }

  // Плеер для локальной библиотеки на этом устройстве: android — внешний Android-плеер (Vimu и др.) через мост приложения,
  // inner — встроенный (Plex транскодирует в HLS). В приложении «Lampa Home» по умолчанию внешний.
  function localPlayerPref() {
    var p = prefs().localPlayer;
    if (!p) p = 'inner';   // по умолчанию штатный плеер Lampa; внешний (VIMU) — запасной, выбирается в настройках
    return (p === 'android' && !androidBridge()) ? 'inner' : p;
  }

  function localUrl(rk, mode) {
    // внешний плеер получает файл целиком (любой кодек), встроенному нужен HLS-транскод
    if (localPlayerPref() === 'android' || externalPlayer() || mode !== 'hls') return BASE + '/local/plex/file/' + rk;
    return BASE + '/local/plex/hls/' + rk + '.m3u8';
  }

  // После возврата из внешнего плеера отправляем позиции просмотра на сервер (мост перенесёт их в kino.pub)
  var extPending = null;
  document.addEventListener('visibilitychange', function () {
    if (document.hidden || !extPending) return;
    var ep = extPending; extPending = null;
    setTimeout(function () {
      var rows = [];
      ep.playlist.forEach(function (p) {
        var v = Lampa.Timeline.view(p.kp.hash);
        if (!v || !(v.time > 1) || !ep.tmdb) return;
        rows.push({
          id: ep.season ? 'tv-' + ep.tmdb + '-s' + ep.season + 'e' + p.kp.video : 'movie-' + ep.tmdb,
          hash: p.kp.hash, card: ep.tmdb + '_' + (ep.season ? 'tv' : 'movie'),
          position: Math.round(v.time), duration: Math.round(v.duration || 0), percent: v.percent || 0, watched_at: Date.now()
        });
      });
      if (rows.length) postTl(rows);
    }, 1500);
  });

  // episodes: [{ rk, season, episode, title, duration, viewOffset }]; для фильма — один элемент (season 0)
  function playLocal(movie, media, episodes, index) {
    var prev = baseCtrl();
    localPlayback(function (cfg) {
      var season = media === 'tv' ? episodes[index].season : 0;
      var list = media === 'tv' ? episodes.filter(function (e) { return e.season === season; }) : episodes;
      var multi = media === 'movie' && list.length > 1;   // серии-«фильмы» Plex
      var startAt = media === 'tv' ? list.indexOf(episodes[index]) : (multi ? index : 0);
      var origName = media === 'tv' ? (movie.original_name || movie.original_title || movie.name) : (movie.original_title || movie.title);
      var title = movie.title || movie.name;
      var playlist = [];

      list.forEach(function (e, li) {
        var number = media === 'tv' ? e.episode : (multi ? li + 1 : 1);
        var hash = Lampa.Utils.hash(media === 'tv' ? [season, season > 10 ? ':' : '', number, origName].join('') : (multi ? origName + '·' + number : origName));
        var tl = Lampa.Timeline.view(hash);
        if (!window.HomeUser && !tl.time && e.viewOffset > 60 && e.duration) {
          tl.time = e.viewOffset; tl.duration = e.duration; tl.percent = Math.round(e.viewOffset / e.duration * 100);
          try { Lampa.Timeline.update(tl); } catch (x) {}
        }
        var entry = {
          title: media === 'tv' ? title + ' · S' + season + 'E' + number + (e.title ? ' · ' + e.title : '') : (multi && e.title ? e.title : title),
          url: localUrl(e.rk, cfg.playback),
          timeline: tl,
          kp: { item: 0, season: season, video: number, hash: hash, native: true }
        };
        if (!externalPlayer() && cfg.playback === 'hls') entry.hls_type = 'hlsjs';
        playlist.push(entry);
      });

      if (localPlayerPref() === 'android') {
        // внешний плеер: позиции вернутся при возврате в приложение, тогда же отправляем их на сервер
        var cur = playlist[Math.max(0, startAt)];
        extPending = { tmdb: parseInt(movie.id, 10) || 0, season: season, playlist: playlist };
        try { Lampa.Android.openPlayer(cur.url, { title: cur.title, timeline: cur.timeline, playlist: playlist, card: movie }); }
        catch (x) { Lampa.Noty.show('Не удалось открыть внешний плеер'); }
        return;
      }

      startPositionPush(null, season, playlist, movie);
      startPlay(playlist, Math.max(0, startAt));
      Lampa.Player.callback(function () {
        stopPositionPush(true);
        Lampa.Controller.toggle(prev);
      });
    });
  }

  function openLocal(movie, media, found) {
    var prev = baseCtrl();
    if (media === 'movie' && found.parts && found.parts.length > 1) {
      // многосерийный «фильм»: серии в Plex — отдельные элементы. Показываем список и играем подряд.
      var origP = movie.original_title || movie.title;
      var parts = found.parts.map(function (p, i) {
        return { rk: p.rk, season: 0, episode: i + 1, title: p.title, duration: p.duration || 0, viewOffset: p.viewOffset || 0, watched: p.watched };
      });
      var firstOpen = -1;
      var items = parts.map(function (p, i) {
        var st = { s: '' };
        try { st = window.__home_state(Lampa.Timeline.view(Lampa.Utils.hash(origP + '·' + (i + 1)))); } catch (x) {}
        var done = p.watched || st.s === 'watched';
        var part = !done && (st.s === 'started' || p.viewOffset > 60);
        if (firstOpen < 0 && !done) firstOpen = i;
        var mk = done ? '<span style="color:#2ecc71;font-weight:700">✓</span> ' : (part ? '<span style="color:#f9a825;font-weight:700">▶</span> ' : '');
        var sub = (p.duration ? Math.round(p.duration / 60) + ' мин' : '') + (done ? ' · просмотрено' : (p.viewOffset > 60 ? ' · остановлено на ' + Math.round(p.viewOffset / 60) + ' мин' : ''));
        return { title: mk + (p.title || ('Серия ' + (i + 1))), subtitle: sub, idx: i, selected: false };
      });
      items.forEach(function (it, i) { it.selected = firstOpen >= 0 ? i === firstOpen : i === 0; });
      return Lampa.Select.show({
        title: (movie.title || movie.name) + ' · серий: ' + parts.length,
        items: items,
        onBack: function () { Lampa.Controller.toggle(prev); },
        onSelect: function (a) { playLocal(movie, 'movie', parts, a.idx); }
      });
    }
    if (media === 'movie') {
      var info = found.info || {};
      return playLocal(movie, 'movie', [{ rk: found.rk, season: 0, episode: 1, title: '', duration: info.duration || 0, viewOffset: info.viewOffset || 0 }], 0);
    }
    $.ajax({
      url: BASE + '/local/episodes?rk=' + found.rk + '&tmdb=' + movie.id, dataType: 'json', timeout: 60000, cache: false,
      success: function (d) {
        var eps = d.episodes || [];
        if (!eps.length) return Lampa.Noty.show('Локальная библиотека: серий нет');
        var seasons = {};
        eps.forEach(function (e) { (seasons[e.season] = seasons[e.season] || []).push(e); });
        var items = Object.keys(seasons).map(function (n) {
          var w = seasons[n].filter(function (e) { return e.watched; }).length;
          return { title: n === '0' ? 'Спецвыпуски' : 'Сезон ' + n, subtitle: seasons[n].length + ' сер.' + (w ? ' · просмотрено ' + w : ''), n: parseInt(n, 10) };
        });
        var pickEpisodes = function (n) {
          Lampa.Select.show({
            title: (movie.name || movie.title) + ' · ' + (n === 0 ? 'спецвыпуски' : 'сезон ' + n),
            items: seasons[n].map(function (e, i) {
              return { title: e.episode + '. ' + (e.title || 'Серия ' + e.episode), subtitle: e.watched ? 'просмотрено' : (e.viewOffset > 60 ? 'остановлено на ' + Math.round(e.viewOffset / 60) + ' мин' : ''), e: e };
            }),
            onBack: function () { openLocal(movie, media, found); },
            onSelect: function (a) { playLocal(movie, 'tv', eps, eps.indexOf(a.e)); }
          });
        };
        if (items.length === 1) return pickEpisodes(items[0].n);
        Lampa.Select.show({
          title: movie.name || movie.title, items: items,
          onBack: function () { Lampa.Controller.toggle(prev); },
          onSelect: function (a) { pickEpisodes(a.n); }
        });
      },
      error: function () { Lampa.Noty.show('Локальная библиотека: нет связи'); }
    });
  }

  // ---------- настройки локальной библиотеки (адрес вручную, включение/отключение) ----------
  function localPost(id, patch, cb) {
    $.ajax({ url: BASE + '/local/config', type: 'POST', contentType: 'application/json', data: JSON.stringify({ id: id, patch: patch }),
      dataType: 'json', success: function () { localCfgCache = null; localCache = {}; if (cb) cb(); }, error: function () { Lampa.Noty.show('Не удалось сохранить'); if (cb) cb(); } });
  }

  function editText(title, value, cb) {
    Lampa.Input.edit({ title: title, value: value || '', free: true, nosave: true }, function (val) { if (val !== undefined && val !== null) cb(String(val).replace(/^\s+|\s+$/g, '')); });
  }

  function openLocalSettings(back) {
    var playerLabel = localPlayerPref() === 'android' ? 'внешний Android-плеер (Vimu и др.)' : 'встроенный (транскод Plex в HLS)';
    var ownItem = [{ title: 'Плеер на этом устройстве', subtitle: playerLabel + (androidBridge() ? '' : ' · внешний недоступен в браузере'), own: true }];
    $.when(
      $.ajax({ url: BASE + '/local/config', dataType: 'json', cache: false }),
      $.ajax({ url: BASE + '/local/status', dataType: 'json', cache: false, timeout: 60000 })
    ).then(function (c, s) {
      var cfg = c[0].sources, st = s[0].sources;
      var STATE = { ok: 'работает', off: 'выключено', not_configured: 'не настроено', unreachable: 'нет связи', no_folder: 'папка не найдена' };
      Lampa.Select.show({
        title: 'Локальная библиотека',
        items: ownItem.concat(cfg.map(function (src) {
          var x = st.filter(function (q) { return q.id === src.id; })[0] || {};
          var where = src.type === 'plex' ? (src.url || 'адрес не задан') : (src.path || '');
          return { title: src.title, subtitle: (STATE[x.state] || x.state) + (x.count ? ' · ' + x.count + ' шт.' : '') + ' · ' + where, src: src };
        })),
        onBack: function () { back(); },
        onSelect: function (a) {
          if (a.own) {
            setPref('localPlayer', localPlayerPref() === 'android' ? 'inner' : 'android');
            return setTimeout(function () { openLocalSettings(back); }, 300);
          }
          setTimeout(function () { localSourceMenu(a.src, back); }, 300);
        }
      });
    }, function () { Lampa.Noty.show('Локальная библиотека: сервер не отвечает'); });
  }

  function localSourceMenu(src, back) {
    var again = function () { setTimeout(function () { openLocalSettings(back); }, 300); };
    var items = [{ title: src.enable === false ? 'Включить' : 'Выключить', subtitle: 'метод можно отключить совсем', act: 'toggle' }];
    if (src.type === 'plex') {
      items.push({ title: 'Адрес сервера', subtitle: src.url || 'не задан', act: 'url' });
      items.push({ title: 'Токен Plex', subtitle: src.has_token ? 'задан' : 'не задан', act: 'token' });
      items.push({ title: 'Воспроизведение', subtitle: src.playback === 'hls' ? 'транскод Plex (HLS) — для встроенного плеера' : 'прямой файл (внешний плеер, Vimu и др.)', act: 'mode' });
    } else {
      items.push({ title: 'Путь к папке', subtitle: src.path || '', act: 'path' });
      if (src.id === 'wrestling') items.push({ title: 'Показывать в «Мои сериалы»', subtitle: src.watching === false ? 'выключено' : 'включено — один сериал «Wrestling» со всеми выпусками по датам', act: 'watching' });
    }
    items.push({ title: 'Назад', act: 'back' });

    Lampa.Select.show({
      title: src.title,
      items: items,
      onBack: again,
      onSelect: function (a) {
        if (a.act === 'toggle') localPost(src.id, { enable: src.enable === false }, again);
        else if (a.act === 'url') editText('Адрес Plex, например http://адрес:32400', src.url, function (v) { localPost(src.id, { url: v }, again); });
        else if (a.act === 'token') editText('Токен Plex (X-Plex-Token)', '', function (v) { if (v) localPost(src.id, { token: v }, again); else again(); });
        else if (a.act === 'path') editText('Путь к папке в контейнере Lampac', src.path, function (v) { localPost(src.id, { path: v }, again); });
        else if (a.act === 'watching') localPost(src.id, { watching: src.watching === false }, again);
        else if (a.act === 'mode') localPost(src.id, { playback: src.playback === 'hls' ? 'file' : 'hls' }, again);
        else again();
      }
    });
  }

  // ---------- плашка «KP» на постерах, если тайтл есть в Кинопаб ----------
  var hasCache = {};
  var hasQueue = {};
  var hasTimer = null;

  function loadHasCache() {
    try {
      var raw = JSON.parse(localStorage.getItem('kp_has_v1') || '{}');
      var now = Date.now();
      Object.keys(raw).forEach(function (k) { if (now - raw[k].t < 6 * 3600 * 1000) hasCache[k] = raw[k]; });
    } catch (e) {}
  }
  function saveHasCache() {
    try { localStorage.setItem('kp_has_v1', JSON.stringify(hasCache)); } catch (e) {}
  }

  function formatSourceBadge(d, kpId) {
    d = d || {};
    var parts = [];
    if (d.kp_new_kp > 0) parts.push('KP+' + d.kp_new_kp);
    if (d.kp_new_tor > 0) parts.push('TOR+' + d.kp_new_tor);
    if (d.kp_new_an > 0) parts.push('AN+' + d.kp_new_an);
    if (d.kp_new_lf > 0) parts.push('LF+' + d.kp_new_lf);
    if (parts.length) return parts.join(' ');
    return (kpId || d.kp_id) ? 'KP' : '';
  }

  function ensureBadgeStack(view) {
    var s = view.querySelector('.card__kstack');
    if (s) return s;
    s = document.createElement('div');
    s.className = 'card__kstack';
    view.appendChild(s);
    return s;
  }

  function setBadgeText(el, text, preserveCounts) {
    if (!text) return;
    var view = el.querySelector('.card__view');
    if (!view) return;
    var stack = ensureBadgeStack(view);
    if (text.indexOf('+') >= 0) {
      var lfb = stack.querySelector('.card__lf') || view.querySelector('.card__lf');
      if (lfb) lfb.remove();
    }
    var b = stack.querySelector('.card__kp') || view.querySelector('.card__kp');
    if (b) {
      if (preserveCounts && b.textContent.indexOf('+') >= 0 && text === 'KP') return;
      if (b.textContent !== text) b.textContent = text;
      if (b.parentNode !== stack) stack.insertBefore(b, stack.firstChild);
      return;
    }
    b = document.createElement('div');
    b.className = 'card__kp';
    b.textContent = text;
    stack.insertBefore(b, stack.firstChild);
  }

  function addBadge(el, kp, extra) {
    if (extra) { setBadgeText(el, 'KP ' + extra, false); return; }
    setBadgeText(el, formatSourceBadge(el.card_data, kp), true);
  }

  var hasInflight = false, hasFailAt = {};
  function kpVisible(el) {
    if (!el || !el.getBoundingClientRect) return false;
    var r = el.getBoundingClientRect();
    return r.width > 0 && r.height > 0 &&
      r.bottom >= -120 && r.top <= (window.innerHeight || 1080) + 120 &&
      r.right >= -120 && r.left <= (window.innerWidth || 1920) + 120;
  }
  function kpScanPaused() {
    return (typeof document !== 'undefined' && document.hidden) ||
      !!(window.Lampa && Lampa.Player && Lampa.Player.opened && Lampa.Player.opened());
  }

  function flushHas() {
    hasTimer = null;
    if (hasInflight) return;
    var keys = Object.keys(hasQueue).slice(0, 40);
    if (!keys.length) return;
    var batch = {};
    keys.forEach(function (k) { batch[k] = hasQueue[k]; delete hasQueue[k]; });
    hasInflight = true;
    $.ajax({
      url: BASE + '/kp/has?keys=' + encodeURIComponent(keys.join(',')), dataType: 'json', timeout: 15000, cache: false, headers: hdr(),
      success: function (d) {
        keys.forEach(function (k) {
          delete hasFailAt[k];
          var kp = d && d[k] ? d[k] : 0;
          if (!kp) return;
          hasCache[k] = { kp: kp, t: Date.now() };
          (batch[k] || []).forEach(function (el) {
            setBadgeText(el, formatSourceBadge(el && el.card_data, kp), true);
          });
        });
        saveHasCache();
      },
      error: function () {
        var now = Date.now();
        keys.forEach(function (k) {
          hasFailAt[k] = now;
          (batch[k] || []).forEach(function (el) {
            try { if (el && el.removeAttribute) el.removeAttribute('data-kp-scanned'); } catch (e) {}
          });
        });
      },
      complete: function () {
        hasInflight = false;
        if (Object.keys(hasQueue).length && !hasTimer) hasTimer = setTimeout(flushHas, 300);
      }
    });
  }

  // Shots — функция CUB, без аккаунта CUB не нужна: убираем пункт меню и кнопку на странице карточки
  function hideShots() {
    $('.menu__item').filter(function () { return $.trim($(this).text()) === 'Shots'; }).remove();
    $('.shots-view-button').remove();
  }

  function scanCards() {
    if (kpScanPaused()) return;
    hideShots();
    if (kpInactive) return;
    var now = Date.now();
    var cards = document.querySelectorAll('.card:not([data-kp-scanned])');
    for (var i = 0; i < cards.length; i++) {
      var el = cards[i];
      var d = el.card_data;
      if (!d) continue;
      if (!kpVisible(el)) continue;
      var id = parseInt(d.id, 10);
      var key = (id && String(d.id) === String(id) && d.source !== 'wrestling')
        ? ((d.name || d.original_name ? 'tv' : 'movie') + ':' + id) : '';
      if (key && hasFailAt[key] && (now - hasFailAt[key] < 60000)) continue;
      el.setAttribute('data-kp-scanned', '1');
      var srcBadge = formatSourceBadge(d, d.kp_id || 0);
      if (d.kp_id) { setBadgeText(el, srcBadge, false); continue; }
      if (srcBadge) setBadgeText(el, srcBadge, false);
      if (!key) continue;
      if (hasCache[key]) { if (hasCache[key].kp) setBadgeText(el, formatSourceBadge(d, hasCache[key].kp), true); continue; }
      (hasQueue[key] = hasQueue[key] || []).push(el);
    }
    if (Object.keys(hasQueue).length && !hasTimer && !hasInflight) hasTimer = setTimeout(flushHas, 400);
  }

  function hookBadges() {
    var style = document.createElement('style');
    style.textContent = '.card__kstack{position:absolute;top:.45em;right:.45em;z-index:3;display:flex;flex-direction:row;flex-wrap:wrap;justify-content:flex-end;align-items:flex-start;max-width:calc(100% - .9em)}' +
      '.card__kstack>*+*{margin-left:.22em}' +
      '.card__kp{background:#f9a825;color:#111;font-weight:700;font-size:.72em;line-height:1.15;padding:.22em .45em;border-radius:.3em;box-shadow:0 0 .3em rgba(0,0,0,.5);white-space:normal;text-align:right;max-width:100%}';
    document.head.appendChild(style);
    loadHasCache();
    if (window.__home_dom_bus && typeof window.__home_dom_bus.on === 'function') {
      window.__home_dom_bus.on(function () { if (!kpScanPaused()) scanCards(); });
    } else {
      var t = null;
      function scheduleScan() {
        if (t) return;
        t = setTimeout(function () { t = null; scanCards(); }, 350);
      }
      new MutationObserver(scheduleScan).observe(document.body, { childList: true, subtree: true });
      if (!window.__kp_scan_timer) {
        window.__kp_scan_timer = setInterval(function () {
          if (!kpScanPaused()) scanCards();
        }, 900);
      }
    }
    scanCards();
  }

  // Конец воспроизведения: одна последняя позиция, как возврат из внешнего плеера. Экран не ждёт.
  var screenAt = 0;
  function hookWatchScreen() {
    Lampa.Listener.follow('activity', function (e) {
      if (!e || e.type !== 'start') return;
      var kp = (e.object && e.object.kp) || (Lampa.Activity.active() && Lampa.Activity.active().kp);
      if (kp !== 'watching' && kp !== 'watching_anime' && kp !== 'watching_cartoons') return;
      var now = Date.now();
      if (now - screenAt < 2000) return;
      screenAt = now;
      $.ajax({ url: BASE + '/kp/screen?kind=watching', timeout: 4000, cache: false, headers: hdr() });
    });
  }

  // Свой логотип вместо штатного (шапка и приветственный экран): домик с «play»
  function brandLogo() {
    var svg = '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 512 512">' +
      '<defs><linearGradient id="a" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="#ffcf4a"/><stop offset="1" stop-color="#ff8a1f"/></linearGradient></defs>' +
      '<path fill="url(#a)" fill-rule="evenodd" d="M256 70 L440 232 Q452 243 452 259 L452 396 Q452 424 424 424 L88 424 Q60 424 60 396 L60 259 Q60 243 72 232 Z ' +
      'M222 232 L222 352 Q222 366 235 359 L334 300 Q346 293 334 286 L235 225 Q222 218 222 232 Z"/></svg>';
    var uri = 'data:image/svg+xml;utf8,' + encodeURIComponent(svg);
    var st = document.createElement('style');
    st.textContent = 'img[src$="logo-icon.svg"],img[src$="logo.svg"]{content:url("' + uri + '")!important}';
    document.head.appendChild(st);
  }

  // Shots (CUB) не нужен: не даём плагину зарегистрировать строку на главной
  function blockShotsRow() {
    try {
      var CR = Lampa.ContentRows, orig = CR.add;
      CR.add = function (row) {
        var t = row ? String(row.name || '') + ' ' + String(row.title || '') : '';
        if (/shots/i.test(t)) return;
        return orig.apply(this, arguments);
      };
    } catch (e) {}
  }

  function wrapCubFilter(origFn, mediaHint) {
    if (!origFn || origFn.__home_avail_wrapped) return origFn;
    var wrapped = function (cb) {
      return origFn(function (json) {
        if (!json || !Array.isArray(json.results) || !json.results.length) {
          cb(json);
          return;
        }
        $.ajax({
          url: BASE + '/home/cub/filter',
          type: 'POST',
          contentType: 'application/json; charset=utf-8',
          dataType: 'json',
          timeout: 9000,
          cache: false,
          headers: hdr(),
          data: JSON.stringify({ results: json.results.slice(0, 40), media: mediaHint || 'movie' }),
          success: function (d) {
            if (d && Array.isArray(d.results)) json.results = d.results;
            cb(json);
          },
          error: function () { cb(json); }
        });
      });
    };
    wrapped.__home_avail_wrapped = true;
    return wrapped;
  }

  function wrapCubAuto(origFn, mediaHint) {
    if (!origFn || origFn.__home_avail_wrapped || origFn.__home_own_row) return origFn;
    var reUrl = /now_playing|on_the_air|top\/fire\//i;
    var reTitle = /сейчас\s+смотрят|now\s+playing|в\s+эфире|on\s+the\s+air|огонь/i;
    var wrapped = function (cb) {
      return origFn(function (json) {
        if (!json || !Array.isArray(json.results) || !json.results.length) { cb(json); return; }
        var match = (json.url && reUrl.test(String(json.url))) || (json.title && reTitle.test(String(json.title)));
        if (!match) { cb(json); return; }
        $.ajax({
          url: BASE + '/home/cub/filter',
          type: 'POST',
          contentType: 'application/json; charset=utf-8',
          dataType: 'json',
          timeout: 9000,
          cache: false,
          headers: hdr(),
          data: JSON.stringify({ results: json.results.slice(0, 40), media: mediaHint || 'movie' }),
          success: function (d) {
            if (d && Array.isArray(d.results)) json.results = d.results;
            cb(json);
          },
          error: function () { cb(json); }
        });
      });
    };
    wrapped.__home_avail_wrapped = true;
    return wrapped;
  }

  // На главной CUB строка «Огонь» (top/fire/) может уехать во 2-3 пакет после «Сейчас смотрят» (now_playing).
  // Переставляем её сразу за «Сейчас смотрят», чтобы обе грузились в первом пакете (parts_limit=6),
  // и прогоняем обе через серверный фильтр качества и русских дорожек (/home/cub/filter).
  function promoteFireRow() {
    try {
      var CR = Lampa.ContentRows;
      if (!CR || typeof CR.call !== 'function' || CR.__home_fire_promoted) return;
      CR.__home_fire_promoted = true;
      var orig = CR.call;
      CR.call = function (screen, params, calls) {
        var res = orig.apply(this, arguments);
        try {
          if (screen === 'main' && Array.isArray(calls) && calls.length > 0) {
            var nowIdx = -1, fireIdx = -1, hasNative = false;
            for (var i = 0; i < calls.length; i++) {
              var s = String(calls[i] || '');
              if (s.indexOf('[native code]') >= 0) hasNative = true;
              if (nowIdx < 0 && (s.indexOf('now_playing') >= 0 || s.indexOf('/movie/now_playing') >= 0)) nowIdx = i;
              if (fireIdx < 0 && s.indexOf('top/fire/') >= 0) fireIdx = i;
            }
            if (nowIdx >= 0 && fireIdx > nowIdx + 1) {
              var fn = calls.splice(fireIdx, 1)[0];
              calls.splice(nowIdx + 1, 0, fn);
              fireIdx = nowIdx + 1;
            }
            if (nowIdx >= 0) calls[nowIdx] = wrapCubFilter(calls[nowIdx], 'movie');
            if (fireIdx >= 0) calls[fireIdx] = wrapCubFilter(calls[fireIdx], 'movie');
            if (nowIdx < 0 || hasNative) {
              for (var k = 0; k < calls.length; k++) {
                if (calls[k] && !calls[k].__home_avail_wrapped && !calls[k].__home_own_row)
                  calls[k] = wrapCubAuto(calls[k], 'movie');
              }
            }
          } else if (screen === 'category' && Array.isArray(calls)) {
            var catMedia = (params && params.url === 'tv') ? 'tv' : 'movie';
            var foundNow = false, catNative = false;
            for (var j = 0; j < calls.length; j++) {
              var cs = String(calls[j] || '');
              if (cs.indexOf('[native code]') >= 0) catNative = true;
              if (cs.indexOf('top/fire/') >= 0) {
                calls[j] = wrapCubFilter(calls[j], catMedia);
              } else if (cs.indexOf('now_playing') >= 0 || cs.indexOf('on_the_air') >= 0) {
                foundNow = true;
                calls[j] = wrapCubFilter(calls[j], catMedia);
              }
            }
            if (!foundNow || catNative) {
              for (var m = 0; m < calls.length; m++) {
                if (calls[m] && !calls[m].__home_avail_wrapped && !calls[m].__home_own_row)
                  calls[m] = wrapCubAuto(calls[m], catMedia);
              }
            }
          }
        } catch (e) {}
        return res;
      };
    } catch (e) {}
  }

  // Долгое удержание: перехватываем раньше штатного меню карточки (не зависим от внутренностей Lampa)
  function hookRowLong() {
    document.addEventListener('hover:long', function (e) {
      try {
        var el = e.target && e.target.closest ? e.target.closest('.card') : null;
        if (!el || !el.card_data) return;
        // у выпусков Wrestling своё меню (просмотрено / убрать из просмотренного) вместо стандартного меню Lampa
        if (el.card_data.wrestling || el.card_data.wrestling_series) {
          e.stopImmediatePropagation();
          e.preventDefault();
          if (window.__wr_menu) window.__wr_menu(el.card_data, el);
          return;
        }
        var mode = null;
        var line = el.closest('.items-line');
        if (line) {
          var t = $.trim($(line).find('.items-line__title').first().text());
          if (t === 'Продолжить просмотр') mode = 'continue';
          else if (t === 'Мои сериалы') mode = 'watching';
          else if (t === 'Мои аниме') mode = 'watching_anime';
          else if (t === 'Мои фильмы') mode = 'my_movies';
        } else {
          var act = Lampa.Activity.active();
          if (act && act.component === 'kp_list' && act.kp === 'watching') mode = 'watching';
          else if (act && act.component === 'kp_list' && act.kp === 'watching_anime') mode = 'watching_anime';
          else if (act && act.component === 'kp_list' && act.kp === 'continue') mode = 'continue';
          else if (act && act.component === 'kp_list' && act.kp === 'my_movies') mode = 'my_movies';
        }
        if (!mode) return;
        e.stopImmediatePropagation();
        e.preventDefault();
        rowMenu(mode, el, el.card_data);
      } catch (x) {}
    }, true);
  }

  // Кнопка Home, когда Lampa Home — домашний экран: закрыть окна и открыть главную
  window.__homeEntered = function () {
    try {
      if (Lampa.Select.opened && Lampa.Select.opened()) Lampa.Select.close();
      if ($('.modal').length) Lampa.Modal.close();
      var comp = Lampa.Activity.active() && Lampa.Activity.active().component;
      if (comp !== 'main') Lampa.Activity.push(mainParams());
      else Lampa.Controller.toContent();
    } catch (e) {}
  };

  // «Назад» из приложения: настройки и поиск закрываем контроллером Lampa (history.back() их не закрывает и зацикливается)
  // Keep episode lists inside the actual viewport, including a safe bottom gap.
  if (Lampa.Select.listener && !window.__homeEpisodeViewport) {
    window.__homeEpisodeViewport = true;
    $('<style>.home-series-select .selectbox__content{display:flex;flex-direction:column;height:100vh!important;max-height:100vh;box-sizing:border-box;padding-bottom:1em;overflow:hidden}.home-series-select .selectbox__head{flex:none}.home-series-select .selectbox__body{height:0!important;min-height:0;flex:1;overflow:hidden}.home-series-select .scroll--mask{-webkit-mask-image:none;mask-image:none}</style>').appendTo('head');
    Lampa.Select.listener.follow('fullshow', function(e) { e.html.toggleClass('home-series-select', !!e.active.home_episodes); });
  }
  // Lampa Media Center: оболочка присваивает window.__mc_ret = 1 при открытии карточки; запоминаем глубину стека Lampa на этой карточке,
  // чтобы «Назад» с неё вёл на оболочку, как бы ни выглядел прежний путь по Lampa
  try {
    var mcV = 0;
    Object.defineProperty(window, '__mc_ret', {
      configurable: true,
      get: function () { return mcV; },
      set: function (v) {
        if (v === 1) {
          var current = Lampa.Activity.active();
          var fresh = current && current.component !== 'main' && current !== window.__mc_shell_origin && window.__mc_lastT && (Date.now() - window.__mc_lastT) < 4000;
          if (fresh) { mcV = 2; window.__mc_base = window.__mc_lastLen; } else { mcV = 3; window.__mc_base = 0; }   // 3 — карточка ещё не открылась
        } else { mcV = v; }
      }
    });
    Lampa.Listener.follow('activity', function (e) {
      if (e && e.type === 'start') {
        window.__mc_lastLen = Lampa.Activity.all().length; window.__mc_lastT = Date.now();
        if (mcV === 3 && Lampa.Activity.active() !== window.__mc_shell_origin && Lampa.Activity.active().component !== 'main') { mcV = 2; window.__mc_base = window.__mc_lastLen; }
      }
    });
    // страховка: если Lampa сама ушла с карточки глубже базы (любой путь назад), возвращаем оболочку
    setInterval(function () {
      try {
        if (mcV === 2 && window.__mc_base && Lampa.Activity.all().length < window.__mc_base && !(Lampa.Select.opened && Lampa.Select.opened())) {
          mcV = 0; window.__mc_base = 0;
          if (window.AndroidJS && AndroidJS.exit) AndroidJS.exit();
        }
      } catch (e1) {}
    }, 400);
  } catch (e0) {}

  window.__homeBack = function () {
    try {
      if ($('body').hasClass('settings--open') || $('body').hasClass('search--open')) { Lampa.Controller.back(); return; }
      // Lampa Media Center: «Назад» на главной странице Lampa — сразу на оболочку (диалог выхода не нужен)
      if (window.AndroidJS && typeof AndroidJS.mcDeviceId === 'function' && AndroidJS.mcDeviceId() && !(Lampa.Select.opened && Lampa.Select.opened()) && !$('.modal').length) {
        var ac = Lampa.Activity.active();
        if (ac && ac.component === 'main') { AndroidJS.exit(); return; }
      }
      // Lampa Media Center: карточка открыта из оболочки — «Назад» возвращает на главный экран оболочки, а не на главную Lampa
      if (window.__mc_ret && !(Lampa.Select.opened && Lampa.Select.opened()) && !$('.modal').length) {
        var all = Lampa.Activity.all();
        // база — глубина стека сразу после открытия той самой карточки (до неё мог остаться любой прежний путь Lampa)
        var base = window.__mc_ret === 2 ? window.__mc_base : 0;   // 3 — открытие ещё не подтверждено: прежнее правило
        var prev = all.length > 1 ? all[all.length - 2] : null;
        if ((base && all.length <= base) || (!base && (all.length <= 2 || !prev || prev.component === 'main'))) {
          window.__mc_ret = 0; window.__mc_base = 0; try { Lampa.Activity.back(); } catch (e2) {}
          if (window.AndroidJS && AndroidJS.exit) { AndroidJS.exit(); return; }
        }
      }
    } catch (e) {}
    window.history.back();
  };

  // Остаток подписки берём из последнего подтверждения закреплённого Chrome.
  function dayWord(n) { var m = n % 10, h = n % 100; return (h > 10 && h < 20) ? 'дней' : m === 1 ? 'день' : (m >= 2 && m <= 4) ? 'дня' : 'дней'; }
  var subExpiry, kpInactive = false, subPollTimer = null;
  function paintSub(d) {
    clearTimeout(subExpiry);
    $('#kp-sub').remove();
    if (!d || !d.has && !d.state) return;
    kpInactive = !!(d.expired === true || d.days === 0 || d.state === 'unassigned' || d.state === 'login_required');
    window.__kp_inactive = kpInactive;
    if (d.state === 'unassigned') return;
    var days = d.state === 'active' && d.has && d.fresh_for_ms > 0 && Number.isInteger(d.days) ? d.days : null;
    var text = days !== null ? 'Кинопаб · ' + (days === 0 ? 'подписка истекла' : days + ' ' + dayWord(days)) :
      d.state === 'login_required' || d.state === 'unassigned' ? 'Кинопаб не активирован' :
      d.state === 'unavailable' ? 'Кинопаб недоступен' : 'Кинопаб';
    var el = $('<div id="kp-sub" style="font-size:1.1em;padding:.3em .8em;border-radius:1em;margin-right:1em;background:' +
      (days !== null && days <= 5 ? '#c62828' : 'rgba(255,255,255,.15)') + ';color:#fff;white-space:nowrap"></div>').text(text);
    var t = $('.head .head__time').first();
    if (t.length) t.before(el); else $('.head__body').first().append(el);
    if (days !== null && d.fresh_for_ms > 0) subExpiry = setTimeout(function () { paintSub({state:'unknown'}); }, d.fresh_for_ms);
  }
  function showSub() {
    clearTimeout(subPollTimer);
    if (typeof document !== 'undefined' && document.hidden) {
      subPollTimer = setTimeout(showSub, kpInactive ? 300000 : 60000);
      return;
    }
    var owner = window.HomeUser && HomeUser.owner;
    $.ajax({ url: BASE + '/home/kp/sub', dataType: 'json', timeout: 5000, cache: false,
      success: function (d) {
        if (owner === (window.HomeUser && HomeUser.owner)) paintSub(d);
        subPollTimer = setTimeout(showSub, kpInactive ? 300000 : 60000);
      },
      error: function (xhr) {
        if (owner === (window.HomeUser && HomeUser.owner))
          paintSub($('#kp-sub').length && xhr.status !== 401 && xhr.status !== 403 ? {state:'unavailable'} : null);
        subPollTimer = setTimeout(showSub, kpInactive ? 300000 : 60000);
      }
    });
  }

  // Lampa Media Center: клавиша Escape с клавиатуры/пульта приходит в страницу как keydown 27, а не системным «Назад» — ведём её тем же путём
  try {
    if (window.AndroidJS && typeof AndroidJS.mcDeviceId === 'function' && AndroidJS.mcDeviceId()) {
      window.addEventListener('keydown', function (e) {
        if (e.keyCode === 27 && window.__homeBack) { e.preventDefault(); e.stopImmediatePropagation(); window.__homeBack(); }
      }, true);
    }
  } catch (e5) {}

  function start() {
    try { $('<style>.view--watchlist.wl-on svg{color:#F9A825}</style>').appendTo('head'); } catch (e) {}
    setTimeout(showSub, 4000);
    hookCardMenu();
    trimSettings();
    hookRowLong();
    blockShotsRow();
    promoteFireRow();
    window.__kp_placeMenu = placeMenu;
    placeMenu();
    var pmTries = 0, pmTimer = setInterval(function () {
      pmTries++;
      placeMenu();
      if (pmTries >= 6 && $('.menu .menu__list [data-action="kp_movies"]').length) { clearInterval(pmTimer); pmTimer = 0; }
      else if (pmTries >= 12) { clearInterval(pmTimer); pmTimer = 0; }
    }, 2500);
    addPlexMenu();
    setTimeout(fixStack, 3500);
    setTimeout(fixStack, 8000);
    brandLogo();
    scheduleChannels();
    function isTorrServerStream(link) {
      return /\/stream(?:\/[^?#]*)?\?(?:[^#]*&)?link=/.test(String(link));
    }
    // один раз на устройстве: фильмы и серии по умолчанию играет штатный плеер Lampa (внешний — запасной, меняется в настройках)
    // «Штатный» плеер Lampa в приложении = наш нативный плеер; «Android» = внешний (VIMU)
    try {
      if (androidBridge() && !window.__home_player_route) {
        window.__home_player_route = true;
        var rf = Lampa.Storage.field;
        Lampa.Storage.field = function (n) {
          var v = rf.apply(this, arguments);
          return ((n === 'player' || n === 'player_torrent') && v === 'inner') ? 'android' : v;
        };
        var op = Lampa.Android.openPlayer;
        Lampa.Android.openPlayer = function (link, data) {
          data = data || {};
          // торренты (ссылка на TorrServer) выбирают плеер своей настройкой «player_torrent», остальное — «player»
          var isTor = !!(data.torrent_hash || (data.timeline && data.timeline.hash && /\/stream[\/?]/.test(String(link))) || isTorrServerStream(link));
          if (data.home_player === undefined && Lampa.Storage.get(isTor ? 'player_torrent' : 'player', 'inner') !== 'android') data.home_player = true;
          return op.call(this, link, data);
        };
      }
    } catch (e) {}
    // Сообщаем приложению выбранные в Lampa типы плеера: решение «встроенный/внешний» принимается нативно (Lampa зовёт AndroidJS.openPlayer мимо JS-обёрток)
    var lastPlayerPrefs = '';
    function pushPlayerPrefs() {
      try {
        if (!(window.AndroidJS && typeof AndroidJS.mcPlayerPrefs === 'function')) return;
        var p1 = String(Lampa.Storage.get('player', 'inner'));
        var p2 = String(Lampa.Storage.get('player_torrent', 'inner'));
        var key = p1 + '|' + p2;
        if (key === lastPlayerPrefs) return;
        AndroidJS.mcPlayerPrefs(p1, p2);
        lastPlayerPrefs = key;
      } catch (eP) {}
    }
    pushPlayerPrefs(); setInterval(pushPlayerPrefs, 5000);
    // Страховка: Lampa зовёт AndroidJS.openPlayer напрямую (мимо Lampa.Android.openPlayer) — решение «встроенный/внешний» принимаем и здесь, по настройкам Lampa
    try {
      if (window.AndroidJS && typeof AndroidJS.openPlayer === 'function' && !window.__home_ajs_wrapped) {
        window.__home_ajs_wrapped = true;
        var ajsOp = AndroidJS.openPlayer.bind(AndroidJS);
        AndroidJS.openPlayer = function (link, json) {
          try {
            var d = JSON.parse(json || '{}');
            if (!d.live && !d.iptv && d.home_player === undefined) {
              var tor = !!(d.torrent_hash || isTorrServerStream(link));
              var pref = Lampa.Storage.get(tor ? 'player_torrent' : 'player', 'inner');
              if (pref !== 'android') d.home_player = true;
              json = JSON.stringify(d);
            }
          } catch (eA) {}
          return ajsOp(link, json);
        };
      }
    } catch (eW) {}
    try {
      // Lampa на Android предлагает для торрентов только «Android»: добавляем «Встроенный» (наш плеер)
      try { Lampa.Params.select('player_torrent', { inner: 'Встроенный', android: 'Android (внешний)' }, 'inner'); } catch (ePT) {}
      // Клиент торрентов: на Android Lampa по умолчанию отдаёт торрент приложению TorrServe (у него свой диалог выбора плеера) —
      // включаем внутренний клиент Lampa, тогда раздача играет выбранным в Lampa плеером (встроенным или внешним)
      // адрес TorrServer задаётся на сервере (веб-панель → TorrServer) и подставляется в Lampa при каждом запуске
      try {
        $.ajax({ url: BASE + '/home/torrserver', dataType: 'json', timeout: 8000, cache: false, success: function (d) {
          if (d && d.url && Lampa.Storage.get('torrserver_url', '') !== d.url) Lampa.Storage.set('torrserver_url', d.url);
        } });
      } catch (eTS) {}
      // (переключатели Lampa хранят значение строкой 'true'/'false', булево значение настройка не читает)
      if (!localStorage.getItem('home_inner_torrclient_v2')) {
        localStorage.setItem('home_inner_torrclient_v2', '1');
        Lampa.Storage.set('internal_torrclient', 'true');
      }
      // один раз: торренты по умолчанию тоже играет встроенный плеер (переключается в настройках Lampa: Плеер для торрентов)
      if (!localStorage.getItem('home_inner_torrent_v1')) {
        localStorage.setItem('home_inner_torrent_v1', '1');
        Lampa.Storage.set('player_torrent', 'inner');
      }
      if (!localStorage.getItem('home_inner_player_v1')) {
        localStorage.setItem('home_inner_player_v1', '1');
        Lampa.Storage.set('player', 'inner');
      }
    } catch (e) {}
    hookWatchScreen();
    hookFullPage();
    hookBadges();
    hookHls();
    hookQualityMenu();
    hookActivity();
    hookAutoRefresh();
    addMenus();
    placeMenu();
    setTimeout(placeMenu, 1500);
    setTimeout(placeMenu, 4000);
    checkAuth(function () {});
    var rowDefs = [
      { name: 'kp_row_continue', title: 'Продолжить просмотр', mode: 'continue', noAuth: true },
      { name: 'kp_row_history', title: 'История', mode: 'history', noAuth: true },
      { name: 'kp_row_watching', title: 'Мои сериалы', mode: 'watching', noAuth: false },
      { name: 'kp_row_mycartoonseries', title: 'Мои мультсериалы', mode: 'watching_cartoons', noAuth: true },
      { name: 'kp_row_movies', title: 'Новые фильмы', mode: 'new_movie', noAuth: true },
      { name: 'kp_row_serials', title: 'Новые сериалы', mode: 'new_serial', noAuth: true },
      { name: 'kp_row_top', title: 'Лучшие новинки', mode: 'top_new', noAuth: true },
      { name: 'kp_row_watching_anime', title: 'Мои аниме', mode: 'watching_anime', noAuth: false },
      { name: 'kp_row_anime', title: 'Аниме', mode: 'anime', noAuth: true },
      { name: 'kp_row_ru_serial', title: 'Отечественные сериалы', mode: 'ru_serial', noAuth: true },
      { name: 'kp_row_ru_movie', title: 'Отечественные фильмы', mode: 'ru_movie', noAuth: true },
      { name: 'kp_row_cartoon', title: 'Мультфильмы', mode: 'new_cartoon', noAuth: true },
      { name: 'kp_row_cartoonseries', title: 'Мультсериалы', mode: 'new_cartoon_series', noAuth: true },
      { name: 'kp_row_mymovies', title: 'Мои фильмы', mode: 'my_movies', noAuth: true },
      { name: 'kp_row_mycartoons', title: 'Мои мультфильмы', mode: 'my_cartoons', noAuth: true }
    ];
    var rowsMap = window.HomeUser && HomeUser.owner && HomeUser.owner.profile && HomeUser.owner.profile.rows ? HomeUser.owner.profile.rows : null;
    var enabledRows = rowDefs.map(function (r, idx) {
      var rule = rowsMap ? rowsMap[r.mode] : null;
      return { def: r, defIdx: idx, order: rule && typeof rule.order === 'number' ? rule.order : idx, enabled: !rule || rule.enabled !== false };
    }).filter(function (x) { return x.enabled; });
    enabledRows.sort(function (a, b) { return a.order !== b.order ? a.order - b.order : a.defIdx - b.defIdx; });
    var otherIdx = 9;
    enabledRows.forEach(function (x) {
      var idx = x.def.mode === 'continue' ? 0 : otherIdx++;
      addRow(x.def.name, x.def.title, x.def.mode, idx, x.def.noAuth);
    });
    window.__kp_rows_registered = true;
    if (window.__wr_registerRow) window.__wr_registerRow();
  }

  window.kp_plugin = { fetchItems: fetchItems, openItem: openItem, publishChannels: publishChannels };

  if (window.appready) start();
  else Lampa.Listener.follow('app', function (e) { if (e.type === 'ready') start(); });
})();
