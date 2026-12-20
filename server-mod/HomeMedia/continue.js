(function () {
  'use strict';
  if (window.plugin_continue_ready) return;
  window.plugin_continue_ready = true;

  var BASE = '{localhost}';
  if (BASE.indexOf('{') === 0) BASE = location.origin;

  // «Продолжить» в карточке. Запоминаем, где и на чём остановились (источник, серия, позиция, признак «досмотрено»), запись общая для
  // всех устройств. Кнопка под блоком кнопок запускает ровно это: тот же источник, ту же серию (или следующую, если эта досмотрена),
  // а звуковую дорожку подставляет память дорожки плеера. Не вышло — говорим причину и предлагаем места, где тайтл есть.
  //
  // Источники подключаются через window.HomeSrc[имя] = { resume(rec, movie, media, ok, fail) }; запись делает общий перехват плеера.
  window.HomeSrc = window.HomeSrc || {};
  var NAMES = { kinopub: 'Кинопаб', anime: 'Аниме', wrestling: 'Wrestling', local: 'Локальная библиотека', url: 'Торрент', lift: 'Lift', collaps: 'Collaps', teamplay: 'TV.TEAM' };
  var ALT_BTN = { kinopub: '.view--kinopub', anime: '.view--anime', local: '.view--local', url: '.view--torrent', torrent: '.view--torrent', lift: '.view--lift', collaps: '.view--collaps', teamplay: '.view--teamplay' };

  function noty(t) { try { Lampa.Noty.show(t); } catch (e) {} }
  function fmt(sec) {
    sec = Math.max(0, Math.round(sec || 0));
    var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60), s = sec % 60;
    return h + ':' + (m < 10 ? '0' : '') + m + ':' + (s < 10 ? '0' : '') + s;
  }

  var TIERS = ['SD', 'HD', 'FHD', '4K'];
  function qFromText(s) {
    s = String(s || '');
    if (/2160|\b4k\b|\buhd\b/i.test(s)) return '4K';
    if (/1080|full ?hd|remux/i.test(s)) return 'FHD';
    if (/\b720/i.test(s)) return 'HD';
    if (/\b(480|576|360)|dvd|sat ?rip|tv ?rip/i.test(s)) return 'SD';
    return '';
  }
  function normV(s) { return String(s || '').toLowerCase().replace(/[^a-zа-я0-9]/g, ''); }

  // профиль Кинопаба этого устройства (например «uhd»): от него зависит, какое качество видит сервер
  function kpq() {
    try { var p = JSON.parse(localStorage.getItem('kp_pref_v1') || '{}').profile; return p ? '&profile=' + encodeURIComponent(p) : ''; } catch (e) { return ''; }
  }
  function maxhQ() {
    try { var h = parseInt(localStorage.getItem('home_maxh_v1') || '0', 10); return h > 0 ? '&max_height=' + h : ''; } catch (e) { return ''; }
  }

  function post(card, rec, ok) {
    try {
      $.ajax({ url: BASE + '/home/lastplay/set?card=' + encodeURIComponent(card), type: 'POST', contentType: 'application/json', data: JSON.stringify(rec), processData: false, timeout: 15000,
        // applied:false — сервер отверг запись (она старше сброса/удаления): считать список серий доставленным нельзя
        success: function (r) { if (r && r.applied === false) return; if (ok) ok(); } });
    } catch (e) {}
  }
  function getRec(card, cb) {
    $.ajax({ url: BASE + '/home/lastplay/get?card=' + encodeURIComponent(card) + kpq(), dataType: 'json', cache: false, timeout: 15000, success: function (d) { cb(d && d.src ? d : null); }, error: function () { cb(null); } });
  }

  // Persist the original add link in the owner's local scope, before playback.
  (function(){
    function key(){var o=window.HomeUser&&HomeUser.owner;return 'home_torrent_refs_v2_'+encodeURIComponent(BASE)+'_'+(o&&o.profile?o.profile.id:'u_default');}
    function load(k){try{return JSON.parse(localStorage.getItem(k)||'{}');}catch(e){return {};}}
    window.__home_torrent_ref=function(hash){
      var row=load(key())[hash];return row&&Date.now()-row.at<30*86400000?row:null;
    };
    function hook(){
      if(!window.Lampa||!Lampa.Torserver||typeof Lampa.Torserver.hash!=='function')return false;
      if(Lampa.Torserver.hash.__homeRef)return true;
      var original=Lampa.Torserver.hash;
      var wrapped=function(request,success,failure){
        var scope=key(),link=String(request&&request.link||'');
        return original.call(this,request,function(result){
          var hash=String(result&&result.hash||'').toLowerCase();
          if(scope===key()&&/^[a-f0-9]{40}$/.test(hash)&&/^(magnet:\?|https?:\/\/)/i.test(link)&&link.length<=2000){
            try{
              var all=load(scope);all[hash]={link:link,at:Date.now()};
              var keys=Object.keys(all).sort(function(a,b){return all[b].at-all[a].at;});
              keys.slice(100).forEach(function(k){delete all[k];});
              localStorage.setItem(scope,JSON.stringify(all));
            }catch(e){}
          }
          if(typeof success==='function')return success.apply(this,arguments);
        },failure);
      };
      wrapped.__homeRef=true;Lampa.Torserver.hash=wrapped;return true;
    }
    if(!hook()){var n=0,t=setInterval(function(){if(hook()||++n>60)clearInterval(t);},500);}
  })();

  // ---------- запись ----------
  function titleKey(data) {
    try {
      if (data && data.home_timeline_only) return '';
      var a = Lampa.Activity.active() || {};
      var c = (data && (data.card || data.movie)) || a.card || a.movie || {};
      if (c.id && /^\d+$/.test(String(c.id))) return c.id + '_' + ((c.media_type === 'tv' || c.name || c.original_name || c.number_of_seasons || c.first_air_date) ? 'tv' : 'movie');
      if (window.__apKey && Date.now() - (window.__apKeyAt || 0) < 15000) return String(window.__apKey);
    } catch (e) {}
    return '';
  }

  function isDone(tl) {
    try { if (window.__home_state) return window.__home_state(tl).s === 'watched'; } catch (e) {}
    var time = tl.time || 0, dur = tl.duration || 0, p = tl.percent || (dur ? time / dur * 100 : 0);
    return dur > 0 ? ((dur - time <= Math.min(600, dur * 0.12) && time >= dur * 0.5) || p >= 90) : false;
  }

  var MAP = {};      // хеш позиции -> { hs, card, title }
  var SENT = {};     // карточка -> { t, h }

  // Native keeps these entries verbatim when building the current file's window.
  // Preserve episode numbers per file: the following file may start another season.
  window.__home_torrent_entry = function (it) {
    var p = { u: String(it.url || ''), t: String(it.title || '').slice(0, 100), h: String(it.timeline && it.timeline.hash || '') };
    var s = parseInt(it.season || (it.hs && it.hs.season), 10), e = parseInt(it.episode || (it.hs && it.hs.ep), 10);
    if (s > 0 && s <= 999 && e > 0 && e <= 9999) { p.s = s; p.e = e; }
    return p;
  };

  function register(obj) {
    if (!obj || obj.iptv || obj.live) return;
    var key = titleKey(obj);
    if (!key) return;
    var items = (obj.playlist && obj.playlist.length) ? obj.playlist : [obj];
    items.forEach(function (it, i) {
      var h = it && it.timeline && it.timeline.hash;
      if (!h || String(h) === '0') return;
      var hs = it.hs;
      if (!hs && it.kp && it.kp.item) hs = { src: 'kinopub', item: it.kp.item, season: it.kp.season || 0, ep: it.kp.video };
      if (!hs) hs = { src: /\/local\/plex\//.test(String(it.url || '')) ? 'local' : 'url', url: String(it.url || ''), q: qFromText(it.title), season: it.season || undefined, ep: it.episode || undefined };
      if (hs.src === 'url' && items.length > 1) {
        // торрент с несколькими сериями: запоминаем окно списка вокруг текущей, чтобы после досмотра включить следующую
        var from = Math.max(0, i - 5), to = Math.min(items.length, i + 45);
        hs = $.extend({}, hs, {
          idx: i - from,
          pl: items.slice(from, to).map(window.__home_torrent_entry)
        });
        // Размер уменьшаем удалением дальних серий, сохраняя целые URL, текущую и следующую.
        while (hs.pl.length > 2 && JSON.stringify(hs).length > 30000) {
          if (hs.idx > 0) { hs.pl.shift(); hs.idx--; } else hs.pl.pop();
        }
      }
      if (hs.src === 'url') {
        var magnet = obj.magnet || obj.MagnetUri || (obj.torrent && (obj.torrent.MagnetUri || obj.torrent.Link)) || '';
        var infohash = '';
        var hm = String(it.url || '').match(/[?&]link=([a-fA-F0-9]{40})/);
        if (hm) infohash = hm[1].toLowerCase();
        if (!infohash && magnet) { var bm = String(magnet).match(/btih:([a-fA-F0-9]{40})/i); if (bm) infohash = bm[1].toLowerCase(); }
        if(!magnet && infohash){var saved=window.__home_torrent_ref(infohash);if(saved)magnet=saved.link;}
        if (magnet || infohash) hs = $.extend({}, hs, { magnet: String(magnet).slice(0, 2000), infohash: infohash });
      }
      MAP[String(h)] = { hs: hs, card: key, title: String(it.title || '').slice(0, 200), pi: i, many: items.length > 1 };
    });
  }

  // Сведения для «Продолжить» по хешу серии: нативный плеер кладёт их в ту же строку просмотра (resume), сервер пишет их вместе с прогрессом в одной транзакции.
  // Список серий торрента, если не помещается в разумный размер, не передаётся — сервер оставляет прежний, а страница досылает его своим путём.
  window.__home_resume = function (h) {
    try {
      var m = MAP[String(h)]; if (!m) return null;
      // список серий раздачи здесь НЕ повторяется: он передаётся плееру один раз на запуск (resume_playlist), у серии только её номер в нём (pi)
      var hs = m.hs, multi = hs.src === 'url' && m.many;
      if (hs.src === 'lift') return JSON.parse(JSON.stringify(
        window.LiftFlow && typeof LiftFlow.persistentResume === 'function'
          ? LiftFlow.persistentResume(hs, m.title)
          : { src: 'lift', item: hs.item, season: hs.season, ep: hs.ep, voice_name: hs.voice_name, codec: hs.codec || 'vp9', protocol: hs.protocol || 'dash', q: hs.q || undefined, edition: hs.edition, binding_revision: hs.binding_revision, title: m.title }
      ));
      var r = { src: hs.src, item: hs.item, season: hs.season, ep: hs.ep, release: hs.release, voice: hs.voice, url: hs.src === 'url' && !(multi && String(hs.url || '').length <= 300) ? hs.url : undefined, q: hs.q || undefined, title: m.title, pi: multi ? m.pi : undefined, magnet: hs.magnet || undefined, infohash: hs.infohash || undefined };
      return JSON.parse(JSON.stringify(r));
    } catch (e) { return null; }
  };

  // Сброс просмотра: серверу сообщаем хеш серии, он сам снимает запись «Продолжить», если она стоит на этой серии как «досмотрено».
  // Не зависит от того, запускали ли серию на этой странице; недошедший сброс помним и повторяем при следующем запуске.
  var RKEY = 'home_lp_reset_v2', RLEG = 'home_lp_reset_legacy';
  // Команда сброса хранит время действия и стабильный id: сервер снимает «Продолжить» только если запись не новее этого времени, подтверждение удаляет именно эту команду.
  // Очередь прежнего формата (список хешей без времени) переносится ОДИН раз: у таких команд дата неизвестна, поэтому они сохраняются отдельно и автоматически не применяются.
  function resetMigrate() {
    try {
      var old = localStorage.getItem('home_lp_reset');
      if (old === null) return;
      var a = JSON.parse(old) || [], leg = JSON.parse(localStorage.getItem(RLEG) || '[]'), cur = JSON.parse(localStorage.getItem(RKEY) || '[]');
      a.forEach(function (x) {
        if (typeof x === 'string') leg.push({ h: x });
        else if (x && x.h && x.u) cur.push({ h: x.h, u: x.u, id: x.id || (x.h + ':' + x.u) });
      });
      localStorage.setItem(RLEG, JSON.stringify(leg.slice(-50)));
      localStorage.setItem(RKEY, JSON.stringify(cur.slice(-30)));
      localStorage.removeItem('home_lp_reset');
    } catch (e) {}
  }
  function resetList() { resetMigrate(); try { return JSON.parse(localStorage.getItem(RKEY) || '[]') || []; } catch (e) { return []; } }
  function resetSave(a) { try { localStorage.setItem(RKEY, JSON.stringify(a.slice(-30))); } catch (e) {} }
  function resetSend(e) {
    try {
      $.ajax({ url: BASE + '/home/lastplay/reset?hash=' + encodeURIComponent(e.h) + '&u=' + e.u, type: 'POST', timeout: 15000,
        success: function () { resetSave(resetList().filter(function (x) { return x.id !== e.id; })); } });
    } catch (x) {}
  }
  function resetNote(h) { var u = Date.now(), e = { h: h, u: u, id: h + ':' + u }; var a = resetList(); a.push(e); resetSave(a); resetSend(e); }
  function resetFlush() { resetList().forEach(resetSend); }

  function note(tl) {
    if (!tl || !tl.hash) return;
    // The native outbox owns this action, including its real position/duration.
    // The UI replay can be only a 100% marker with time=duration=0; posting it
    // again would overwrite the transaction's exact LastPlay values.
    if (tl.home_native) return;
    // сброс — собственное действие пользователя: строка, полученная с сервера, новой команды не порождает (сервер сам снимает «Продолжить» при принятии reset)
    if (!tl.received && !(tl.time || 0) && !(tl.percent || 0) && !isDone(tl)) {
      var rh = String(tl.hash);
      if (/^[0-9A-Za-z_.-]{1,60}$/.test(rh)) {
        var mm = MAP[rh]; if (mm && SENT[mm.card] && SENT[mm.card].h === tl.hash) SENT[mm.card] = null;
        resetNote(rh);
      }
      return;
    }
    if (tl.received) return;                          // полученная отметка не является новым действием страницы
    var m = MAP[String(tl.hash)];
    if (!m) return;
    var done = isDone(tl), now = Date.now(), last = SENT[m.card];
    if ((tl.time || 0) < 30 && !done) return;                                   // только что запустили
    if (!done && last && last.h === tl.hash && now - last.t < 15000) return;    // не чаще раза в 15 секунд
    // список серий торрента отправляем, пока сервер не подтвердил его получение (иначе потерянный первый пакет ломал «следующую серию»)
    var firstForHash = !(last && last.h === tl.hash && last.plOk);
    SENT[m.card] = { t: now, h: tl.hash, done: done, plOk: last && last.h === tl.hash && last.plOk };
    var hs = m.hs;
    post(m.card, {
      src: hs.src, item: hs.item, season: hs.season, ep: hs.ep, release: hs.release, voice: hs.voice, voice_name: hs.voice_name, codec: hs.codec, protocol: hs.protocol, edition: hs.edition, binding_revision: hs.binding_revision, url: hs.src === 'url' ? hs.url : undefined, magnet: hs.magnet || undefined, infohash: hs.infohash || undefined,
      pl: hs.pl && firstForHash ? hs.pl : undefined, idx: hs.pl && firstForHash ? hs.idx : undefined, plKeep: hs.pl && !firstForHash ? true : undefined,
      q: hs.q || undefined, title: m.title, pos: Math.round(tl.time || 0), dur: Math.round(tl.duration || 0), done: done, hash: String(tl.hash), at: (tl.home_native && tl.updated) ? tl.updated : now
    }, function () { var s = SENT[m.card]; if (s && s.h === tl.hash) s.plOk = true; });
  }

  function hookRecorder() {
    var tries = 0;
    var t = setInterval(function () {
      tries++;
      try {
        if (window.Lampa && Lampa.Player && Lampa.Timeline && !Lampa.Player.__hsWrapped) {
          var op = Lampa.Player.play;
          Lampa.Player.play = function (obj) { try { register(obj); } catch (e) {} return op.apply(this, arguments); };
          Lampa.Player.__hsWrapped = true;
          var ou = Lampa.Timeline.update;
          Lampa.Timeline.update = function (tl) { var r = ou.apply(this, arguments); try { note(tl); } catch (e) {} return r; };
          clearInterval(t);
        }
      } catch (e) {}
      if (tries > 80) clearInterval(t);
    }, 500);
  }

  // ---------- запуск ----------
  function fallback(rec, movie, media, render, reason) {
    var prev = 'content';
    try { prev = Lampa.Controller.enabled().name || 'content'; } catch (e) {}
    var failedBtn = ALT_BTN[rec.src];
    var items = [];
    [['.view--kinopub', 'Кинопаб'], ['.view--collaps', 'Collaps'], ['.view--teamplay', 'TV.TEAM'], ['.view--anime', 'Аниме (AniLibria / AnimeLib)'], ['.view--local', 'Локальная библиотека'], ['.view--torrent', 'Торренты'], ['.view--lift', 'Lift']].forEach(function (a) {
      if (a[0] !== failedBtn && render.find(a[0]).length) items.push({ title: 'Играть · ' + a[1], sel: a[0] });
    });
    if (failedBtn && render.find(failedBtn).length) items.push({ title: 'Выбрать вручную · ' + (NAMES[rec.src] || rec.src), sel: failedBtn });
    var title = 'Невозможно продолжить: ' + (NAMES[rec.src] || rec.src) + ' — ' + reason;
    if (!items.length) { noty(title); return; }
    Lampa.Select.show({
      title: title,
      items: items,
      onBack: function () { Lampa.Controller.toggle(prev); },
      onSelect: function (a) {
        Lampa.Controller.toggle(prev);
        setTimeout(function () { render.find(a.sel).first().trigger('hover:enter'); }, 350);
      }
    });
  }

  function createCancelToken() {
    var activity = Lampa.Activity && Lampa.Activity.active();
    var owner = window.HomeUser && window.HomeUser.owner;
    var callbacks = [];
    var token = {
      cancelled: false,
      onCancel: function (fn) {
        if (typeof fn !== 'function') return;
        if (token.cancelled) { try { fn(); } catch (e) {} return; }
        callbacks.push(fn);
      },
      isActive: function () {
        var now = activity && Lampa.Activity.active();
        return !token.cancelled && owner === (window.HomeUser && window.HomeUser.owner)
          && (!activity || (now && now.activity === activity.activity));
      },
      cancel: function () {
        if (token.cancelled) return;
        token.cancelled = true;
        var list = callbacks.splice(0, callbacks.length);
        list.forEach(function (fn) { try { fn(); } catch (e) {} });
      }
    };
    return token;
  }

  function run(rec, movie, media, render) {
    var A = window.HomeSrc[rec.src] || (rec.src === 'torrent' ? window.HomeSrc.url : null);
    if (!A || !A.resume) return fallback(rec, movie, media, render, 'этот источник не поддерживает продолжение');
    var settled = false;
    var token = createCancelToken();
    noty('Продолжаю: ' + (NAMES[rec.src] || rec.src) + '…');
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      token.cancel();
      if (token.isActive()) fallback(rec, movie, media, render, 'источник не ответил');
    }, 25000);
    try {
      A.resume(rec, movie, media,
        function () { if (settled) return; settled = true; clearTimeout(timer); },
        function (why) { if (settled) return; settled = true; clearTimeout(timer); if (token.isActive()) fallback(rec, movie, media, render, why || 'нет потока'); },
        token);
    } catch (e) {
      if (!settled) { settled = true; clearTimeout(timer); token.cancel(); if (token.isActive()) fallback(rec, movie, media, render, 'ошибка запуска'); }
    }
  }

  // запуск выбранного варианта (другой источник или озвучка) для целевой серии
  function runAlt(alt, target, rec, movie, media, render) {
    var settled = false;
    var token = createCancelToken();
    var timer = setTimeout(function () {
      if (settled) return;
      settled = true;
      token.cancel();
      if (token.isActive()) fallback(rec, movie, media, render, 'вариант не ответил');
    }, 25000);
    var fail = function (why) {
      if (settled) return;
      settled = true;
      clearTimeout(timer);
      if (token.isActive()) fallback(rec, movie, media, render, why || 'нет потока');
    };
    var ok = function () { if (settled) return; settled = true; clearTimeout(timer); };
    noty('Продолжаю: ' + alt.name + '…');
    try {
      if (alt.src === 'kinopub' && window.HomeSrc.kinopub) {
        window.HomeSrc.kinopub.resume({ src: 'kinopub', item: alt.kp, season: target.season, ep: media === 'movie' ? null : target.ep, done: false }, movie, media, ok, fail, token);
      } else if (alt.src === 'lift' && window.HomeSrc.lift) {
        window.HomeSrc.lift.resume({ src: 'lift', item: alt.item, season: target.season, ep: media === 'movie' ? null : target.ep, done: false }, movie, media, ok, fail, token);
      } else if (alt.src === 'anime' && window.HomeSrc.anime && window.HomeSrc.anime.playAlt) {
        window.HomeSrc.anime.playAlt(movie, media, alt, target, ok, fail, token);
      } else fail('вариант не поддерживается');
    } catch (e) { fail('ошибка запуска'); }
  }

  // «Продолжить» запускает прежний источник сразу, без вопросов
  function resume(rec, movie, media, render) { run(rec, movie, media, render); }

  // Лучшее качество: спрашиваем у сервера, где ещё есть нужная серию (или тот же фильм) и в каком качестве. Отличия допустимы: другая озвучка,
  // другой источник. Результат — отсортированный список вариантов (лучшее качество, та же озвучка, тот же источник — выше) и цель.
  function betterOptions(a, rec, media) {
    var target = (a && a.target) || {};
    if (!a || target.exists === false) return null;
    var cur = rec.q ? TIERS.indexOf(rec.q) : -1;
    var need = cur >= 0 ? cur : 1;                       // качество прошлого просмотра неизвестно — считаем HD
    var vlab = normV(rec.voice || rec.voice_name || rec.voiceLabel);
    var list = [];
    (a.alts || []).forEach(function (x) {
      if (x.tier <= need) return;
      var voices = (x.src === 'kinopub' || x.src === 'lift') ? (x.voices || []) : (x.voice ? [x.voice] : []);
      var same = !!vlab && voices.some(function (v) { var n = normV(v); return n && (n.indexOf(vlab) >= 0 || vlab.indexOf(n) >= 0); });
      list.push({ act: 'alt', alt: x, tier: x.tier, same: same, sameSrc: x.src === rec.src, voices: voices });
    });
    if (a.torrent && a.torrent.tier > need && rec.src !== 'url') list.push({ act: 'torrent', tier: a.torrent.tier, torr: a.torrent, same: false, sameSrc: false, voices: [] });
    if (!list.length) return null;
    list.sort(function (x, y) { return (y.tier - x.tier) || ((y.same ? 1 : 0) - (x.same ? 1 : 0)) || ((y.sameSrc ? 1 : 0) - (x.sameSrc ? 1 : 0)); });
    return { target: target, list: list, hasVoice: !!vlab };
  }

  function optTitle(o) {
    if (o.act === 'torrent') return TIERS[o.tier] + ' · торренты';
    return TIERS[o.tier] + ' · ' + o.alt.name + (o.alt.src === 'anime' && o.voices.length ? ' · ' + o.voices[0] : '');
  }
  function optNote(o, hasVoice) {
    if (o.act === 'torrent') return (o.torr.coarse ? 'по сериалу в целом · ' : '') + 'откроется список раздач, позиция сохранится';
    var v = o.voices.length ? 'озвучка: ' + o.voices.join(', ') : 'озвучку выберете в плеере';
    return v + (o.voices.length && hasVoice ? (o.same ? ' · та же озвучка' : ' · другая озвучка') : '');
  }

  function startOption(o, opt, rec, movie, media, render) {
    if (o.act === 'torrent') { render.find('.view--torrent').first().trigger('hover:enter'); return; }
    runAlt(o.alt, opt.target, rec, movie, media, render);
  }

  function compactEnabled() {
    try { return localStorage.getItem('home_compact_card_v1') !== '0'; } catch (e) { return true; }
  }
  function ensureContinueRow(render, after) {
    if (!render || !render.length) return null;
    var row = render.find('.cp-continue-row').first();
    if (!row.length) {
      row = $('<div class="cp-continue-row"></div>');
      if (after && after.length) after.before(row);
      else {
        var cont = render.find('.full-start-new__buttons, .full-start__buttons').first();
        if (cont.length) cont.after(row);
        else render.find('.full-start__body, .full-start-new__body').first().append(row);
      }
    }
    if (after && after.length && !after.parent().is(row)) row.append(after);
    return row;
  }
  function cleanupContinueRow(render) {
    if (!render || !render.length) return;
    render.find('.cp-continue-row').each(function () {
      var r = $(this);
      if (!r.find('.view--continue, .view--continue-better').length) r.remove();
    });
  }

  function addBetterButton(e, movie, media, rec, render, after) {
    var episodic = media === 'tv' && rec.ep != null;
    if (!((media === 'movie' || episodic) && !(rec.pl && rec.pl.length))) return;
    var next = !!rec.done && episodic;
    $.ajax({
      url: BASE + '/home/alts?media=' + media + '&tmdb=' + movie.id + '&season=' + (rec.season || 0) + '&ep=' + (rec.ep || 0) + '&next=' + (next ? 'true' : 'false') + kpq() + maxhQ(),
      dataType: 'json', cache: false, timeout: 20000,
      success: function (a) {
        var opt = betterOptions(a, rec, media);
        if (!opt || render.find('.view--continue-better').length || !document.body.contains(after[0])) return;
        var best = opt.list[0];
        var where = rec.done && opt.target.ep != null ? 'серия ' + opt.target.ep + (opt.target.season ? ' · сезон ' + opt.target.season : '')
          : (rec.pos > 0 ? 'с ' + fmt(rec.pos) : '');
        var more = opt.list.length > 1 ? ' · ещё ' + (opt.list.length - 1) : '';
        var text = 'Смотреть в лучшем качестве · ' + optTitle(best) + (where ? ' · ' + where : '') + more;
        var btn = $('<div class="full-start__button selector view--continue-better">' +
          '<svg viewBox="0 0 24 24" width="22" height="22" fill="currentColor" style="vertical-align:middle;margin-right:.4em;flex-shrink:0"><path d="M12 2l3 7 7 .6-5.3 4.7 1.6 7L12 17.6 5.7 21.3l1.6-7L2 9.6 9 9z"/></svg><span class="cp-cont-lbl" style="vertical-align:middle"></span></div>');
        btn.find('span').text(text);
        btn.append('<div class="cont-note"></div>');
        btn.find('.cont-note').text(optNote(best, opt.hasVoice));
        btn.on('hover:enter', function () {
          if (opt.list.length === 1) return setTimeout(function () { startOption(best, opt, rec, movie, media, render); }, 250);
          var prev = 'content';
          try { prev = Lampa.Controller.enabled().name || 'content'; } catch (x) {}
          Lampa.Select.show({
            title: 'Лучшее качество' + (where ? ' · ' + where : ''),
            items: opt.list.map(function (o) { return { title: optTitle(o), subtitle: optNote(o, opt.hasVoice), o: o }; }),
            onBack: function () { Lampa.Controller.toggle(prev); },
            onSelect: function (it) { Lampa.Controller.toggle(prev); setTimeout(function () { startOption(it.o, opt, rec, movie, media, render); }, 300); }
          });
        });
        var row = ensureContinueRow(render, after);
        if (row && row.length) row.append(btn);
        else after.after(btn);
        try { Lampa.Controller.collectionAppend(btn); } catch (x) {}
      }
    });
  }

  // ---------- кнопка ----------
  // Следующая серия после досмотренной: {season, ep}; null — дальше ничего нет (кнопку не показываем); undefined — не удалось узнать
  function tmdbNext(movie, season, ep) {
    try {
      var seasons = movie.seasons, last = movie.last_episode_to_air;
      if (!season || !seasons || !seasons.length || !last) return undefined;
      var cnt = 0, hasNext = false;
      seasons.forEach(function (s) { if (s.season_number === season) cnt = s.episode_count || 0; if (s.season_number === season + 1) hasNext = true; });
      var cand = null;
      if (cnt && ep + 1 <= cnt) cand = { season: season, ep: ep + 1 };
      else if (hasNext) cand = { season: season + 1, ep: 1 };
      if (!cand) return null;
      var aired = cand.season < last.season_number || (cand.season === last.season_number && cand.ep <= last.episode_number);
      return aired ? cand : null;
    } catch (e) { return undefined; }
  }
  function resolveNext(rec, movie, media, cb) {
    if (!(rec.done && media === 'tv' && rec.ep != null) || (rec.pl && rec.pl.length)) return cb(undefined);
    var ep = parseInt(rec.ep, 10), season = parseInt(rec.season, 10) || 0;
    if (rec.src === 'kinopub' && rec.item && window.HomeSrc && window.HomeSrc.kinopub && window.HomeSrc.kinopub.next) {
      return window.HomeSrc.kinopub.next({ item: rec.item, season: season, ep: ep }, function (n) { cb(n === undefined ? tmdbNext(movie, season, ep) : n); }, movie);
    }
    cb(tmdbNext(movie, season, ep));
  }

  function label(rec, voice) {
    voice = voice || rec.voice_name || rec.voice || '';
    var parts = ['Продолжить', NAMES[rec.src] || rec.src];
    if (rec.q) parts.push(rec.q);
    var hasList = rec.pl && rec.pl.length && rec.idx != null;
    if (rec.done) {
      if (hasList) {
        if (rec.idx + 1 >= rec.pl.length) return null;      // последняя серия раздачи
        parts.push('следующая: ' + (rec.pl[rec.idx + 1].t || 'серия'));
        if (voice) parts.push('звук ' + voice);
        return parts.join(' · ');
      }
      if (rec.ep == null) return null;                       // фильм досмотрен — продолжать нечего
      parts.push('следующая серия');
    } else if (rec.pos > 0) parts.push(fmt(rec.pos));
    if (hasList && !rec.done && rec.pl[rec.idx] && rec.pl[rec.idx].t) parts.push(rec.pl[rec.idx].t);
    if (rec.done && rec.nxt) { parts.push('сезон ' + rec.nxt.season); parts.push('серия ' + rec.nxt.ep); }
    else {
      if (rec.season) parts.push('сезон ' + rec.season);
      if (rec.ep != null) parts.push('серия ' + (rec.done ? (parseInt(rec.ep, 10) + 1) : rec.ep));
    }
    if (voice) parts.push('звук ' + voice);
    return parts.join(' · ');
  }

  function addButton(e, movie, media, rec, voice) {
    if (rec && rec.no_ru_audio) return;                 // серия только с субтитрами: «Продолжить» не показываем
    var render = e.object.activity.render();
    if (!render || !render.length || !render[0] || !document.body.contains(render[0])) return;
    if (render.find('.view--continue').length || Number(rec.at || 0) <= (render.data('home-movie-reset-at') || -1)) return;
    var text = label(rec, voice);
    if (!text) return;
    rec.voiceLabel = voice || '';
    var btn = $('<div class="full-start__button selector view--continue">' +
      '<svg viewBox="0 0 24 24" width="22" height="22" fill="currentColor" style="vertical-align:middle;margin-right:.4em;flex-shrink:0"><path d="M8 5v14l11-7z"/></svg><span class="cp-cont-lbl" style="vertical-align:middle"></span></div>');
    btn.find('span').text(text);
    btn.on('hover:enter', function () { setTimeout(function () { resume(rec, movie, media, render); }, 250); });
    btn.on('hover:long', function () {
      // удержание: забыть запись (кнопка исчезнет)
      $.ajax({ url: BASE + '/home/lastplay/delete?card=' + encodeURIComponent(movie.id + '_' + media), type: 'POST', timeout: 15000, success: function () { try { Lampa.Favorite.remove('history', movie); } catch (e) {} btn.remove(); render.find('.view--continue-better').remove(); cleanupContinueRow(render); noty('Запись «Продолжить» удалена'); } });
    });
    var row = ensureContinueRow(render, null);
    if (row && row.length) row.append(btn);
    else {
      var cont = render.find('.full-start-new__buttons').first();
      if (!cont.length) cont = render.find('.full-start__buttons').first();
      if (cont.length) cont.after(btn);
      else render.find('.full-start__body, .full-start-new__body').first().append(btn);
    }
    try { Lampa.Controller.collectionAppend(btn); } catch (x) {}
    addBetterButton(e, movie, media, rec, render, btn);
  }

  function hookFull() {
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.data || !e.data.movie) return;
      var movie = e.data.movie;
      var media = (e.object && e.object.method) || (movie.name ? 'tv' : 'movie');
      var id = parseInt(movie.id, 10);
      if (!id || String(movie.id) !== String(id)) return;
      var card = id + '_' + media;
      getRec(card, function (rec) {
        if (!rec) return;
        resolveNext(rec, movie, media, function (nxt) {
          // досмотрена последняя вышедшая серия — продолжать нечего: кнопки «Продолжить» нет
          if (nxt === null) return;
          if (nxt) rec.nxt = nxt;
        $.ajax({
          url: BASE + '/home/audio?key=' + encodeURIComponent(card), dataType: 'json', cache: false, timeout: 8000,
          success: function (a) { addButton(e, movie, media, rec, a && a.label ? String(a.label).split(' · ')[0] : ''); },
          error: function () { addButton(e, movie, media, rec, ''); }
        });
        });
      });
    });
  }

  // ---------- запуск «по ссылке» (торренты и всё без своего адаптера) ----------
  // сервер раздачи (TorrServer) отвечает? Ответ нужен только как «жив»: тело отбрасываем сразу
  function reach(url, cb) {
    var done = false, ctl = null;
    try { ctl = new AbortController(); } catch (e) {}
    var t = setTimeout(function () { if (!done) { done = true; try { if (ctl) ctl.abort(); } catch (e) {} cb(false); } }, 7000);
    try {
      fetch(url, { mode: 'no-cors', signal: ctl ? ctl.signal : undefined }).then(function () {
        if (done) return; done = true; clearTimeout(t); try { if (ctl) ctl.abort(); } catch (e) {} cb(true);
      }, function () { if (done) return; done = true; clearTimeout(t); cb(false); });
    } catch (e) { done = true; clearTimeout(t); cb(true); }
  }

  window.HomeSrc.url = {
    resume: function (rec, movie, media, ok, fail) {
      var playlist, start;
      if (rec.pl && rec.pl.length && rec.idx != null) {
        start = rec.done ? rec.idx + 1 : rec.idx;
        if (start >= rec.pl.length) return fail('следующей серии в раздаче нет');
        playlist = rec.pl.map(function (p, i) {
          var s = parseInt(p.s, 10), e = parseInt(p.e, 10);
          // Older records know only the current episode. Never assign it to the next file.
          if (!(s > 0 && e > 0) && i === rec.idx) { s = parseInt(rec.season, 10); e = parseInt(rec.ep, 10); }
          return { title: p.t, url: p.u, timeline: Lampa.Timeline.view(p.h), season: s > 0 ? s : undefined, episode: e > 0 ? e : undefined };
        });
      } else {
        if (rec.done) return fail('серия досмотрена, следующую нужно выбрать в раздаче');
        if (!rec.url) return fail('нет ссылки на поток');
        playlist = [{ title: rec.title || movie.title || movie.name, url: rec.url, timeline: Lampa.Timeline.view(rec.hash), season: rec.season, episode: rec.ep }];
        start = 0;
      }
      // The WebView is paused while the native player runs. Pass the same
      // timeline identity and the bounded torrent window to native code so
      // HomePlayerActivity can persist position/duration without relying on
      // a later Lampa.Timeline.update callback from the page.
      var cardKey = String(movie.id) + '_' + media;
      var resumeList = playlist.map(function (p) {
        var entry = { u: String(p.url || ''), t: String(p.title || '').slice(0, 100), h: String(p.timeline && p.timeline.hash || '') };
        if (p.season > 0 && p.episode > 0) { entry.s = p.season; entry.e = p.episode; }
        return entry;
      });
      var metas = playlist.map(function (p, i) {
        var season = p.season, ep = p.episode;
        var id = media === 'tv' && season != null && ep != null
          ? 'tv-' + movie.id + '-s' + season + 'e' + ep
          : (media === 'tv' ? 'tl-' + p.timeline.hash : 'movie-' + movie.id);
        var r = { src: 'url', url: String(p.url || ''), hash: String(p.timeline && p.timeline.hash || ''), title: p.title || movie.title || movie.name, season: season, ep: ep, pi: i };
        return { id: id, h: r.hash, c: cardKey, r: r };
      });
      var native = $.extend({}, playlist[start]);
      native.playlist = playlist;
      native.tl_meta = JSON.stringify(metas);
      native.resume_playlist = JSON.stringify(resumeList);
      var hash = String(rec.infohash || '').toLowerCase();
      if (!/^[a-f0-9]{40}$/.test(hash)) {
        var found = String(playlist[start].url || '').match(/[?&]link=([a-fA-F0-9]{40})/);
        hash = found ? found[1].toLowerCase() : '';
      }
      function playNow() {
        playlist.forEach(function(p,i){resumeList[i].u=p.url;metas[i].r.url=p.url;});
        native=$.extend({},playlist[start]);native.playlist=playlist;
        native.tl_meta=JSON.stringify(metas);native.resume_playlist=JSON.stringify(resumeList);
        if(rec.magnet)native.magnet=rec.magnet;
        window.__apKey = movie.id + '_' + media; window.__apKeyAt = Date.now();
        if (window.__kp_release) window.__kp_release();
        Lampa.Player.play(native);
        Lampa.Player.playlist(playlist);
        ok();
      }
      function statTorrent(done) {
        var base = '';
        try { base = String((Lampa.Torserver && Lampa.Torserver.url && Lampa.Torserver.url()) || '').replace(/\/$/, ''); } catch (e) {}
        if (!base || !/^[a-f0-9]{40}$/.test(hash)) return done(false);
        function get() {
          $.ajax({
            url: base + '/torrents', type: 'POST', contentType: 'application/json', dataType: 'json', timeout: 8000,
            data: JSON.stringify({ action: 'get', hash: hash }),
            success: function (d) {
              if(!d||!d.file_stats||!d.file_stats.length)return done(false);
              try {
                playlist.forEach(function(p){
                  var old=new URL(p.url,location.href),link=old.searchParams.get('link');
                  if(String(link||'').toLowerCase()!==hash)throw Error('different_torrent');
                  var index=old.searchParams.get('index');
                  if(index===null||!/^\d+$/.test(index))throw Error('missing_file');
                  var file=d.file_stats.filter(function(f){return String(f.id)===String(index);})[0];
                  if(!file)throw Error('missing_file');
                  var fresh=new URL(base+'/stream');
                  fresh.searchParams.set('link',hash);fresh.searchParams.set('index',String(file.id));fresh.searchParams.set('play','');
                  p.url=fresh.toString();
                });
                done(true);
              } catch(e){done(false);}
            },
            error: function () { done(false); }
          });
        }
        if (!rec.magnet) return get();
        $.ajax({
          url: base + '/torrents', type: 'POST', contentType: 'application/json', dataType: 'json', timeout: 12000,
          data: JSON.stringify({ action: 'add', link: String(rec.magnet), title: rec.title || '', save_to_db: true }),
          complete: function () { setTimeout(get, 700); }
        });
      }
      if (/^[a-f0-9]{40}$/.test(hash)) statTorrent(function (alive) {
        if (!alive) return fail('сервер раздачи не отвечает (TorrServer недоступен или раздача удалена)');
        playNow();
      });
      else reach(playlist[start].url, function (alive) {
        if (!alive) return fail('сервер раздачи не отвечает (TorrServer недоступен или раздача удалена)');
        playNow();
      });
    }
  };

  window.HomeSrc.local = window.HomeSrc.url;


  // ---------- озвучки на карточке: где какие есть (Кинопаб, аниме-источники, торренты) ----------
  // Три части запрашиваются параллельно и появляются по мере готовности; последний результат хранится на устройстве (6 часов) и показывается
  // сразу при открытии карточки, а свежие данные подменяют его, когда придут.
  var TCOL = ['#bdbdbd', '#a5d6a7', '#81d4fa', '#ffd54f'];
  function vtag(tier) { return $('<span style="font-weight:700;margin-left:.25em"></span>').css('color', TCOL[tier] || '#fff').text(TIERS[tier]); }

  function paintVoices(box, st) {
    box.empty();
    var rows = [];
    if ((st.kinopub && st.kinopub.length) || st.kinopub_q) rows.push({ name: 'Кинопаб', q: st.kinopub_q, items: (st.kinopub && st.kinopub.length) ? st.kinopub : ['Русский'], max: 6 });
    if (st.collaps && st.collaps.length) rows.push({ name: 'Collaps', q: st.collaps_q, items: st.collaps, max: 6 });
    if (st.lift && st.lift.length) rows.push({ name: 'Lift', q: st.lift_q, items: st.lift, max: 6 });
    if ((st.teamplay && st.teamplay.length) || st.teamplay_q) rows.push({ name: 'TV.TEAM', q: st.teamplay_q, items: (st.teamplay && st.teamplay.length) ? st.teamplay : ['Русский'], max: 6 });
    if (st.torrents && st.torrents.length) rows.push({ name: 'Торренты', q: st.torrents_q, items: st.torrents.map(function (t) { return t.voice; }), max: 7 });
    if (st.anime && st.anime.length) rows.push({ name: 'Аниме', q: st.anime_q, items: st.anime.map(function (a) { return a.voice; }), max: 6 });
    if (!rows.length) return;
    // по строке на источник: «Кинопаб   Видео: FHD WEB-DL   Перевод: озвучки»
    var grid = $('<div class="cp-voices-grid"></div>');
    rows.forEach(function (r) {
      grid.append($('<div class="cp-v-name"></div>').text(r.name));
      var v = $('<div class="cp-v-q"></div>');
      v.append($('<span style="color:#ffb74d;font-weight:700"></span>').text('Видео: '));
      v.append($('<span style="color:#fff;font-weight:600"></span>').text(r.q || '—'));
      grid.append(v);
      var cleanItems = r.items
        .filter(function (v) { return !/\((?:KAZ|GEO|UZB|UKR|UA|ENG|ORIG|ORIGINAL)\)/i.test(String(v || '')); })
        .map(function (v) { return String(v || '').replace(/\s*\(RUS\)\s*$/i, '').trim(); })
        .filter(Boolean);
      if (!cleanItems.length) cleanItems = r.items;
      var shown = cleanItems.slice(0, r.max).join(', ');
      if (cleanItems.length > r.max) shown += ' и ещё ' + (cleanItems.length - r.max);
      var t = $('<div class="cp-v-t"></div>');
      t.append($('<span style="color:#4fc3f7;font-weight:700"></span>').text('Перевод: '));
      t.append($('<span style="color:#fff;font-weight:500"></span>').text(shown));
      grid.append(t);
    });
    box.append(grid);
  }

  function hookVoices() {
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.data || !e.data.movie) return;
      var movie = e.data.movie;
      var media = (e.object && e.object.method) || (movie.name ? 'tv' : 'movie');
      var id = parseInt(movie.id, 10);
      if (!id || String(movie.id) !== String(id)) return;
      var render = e.object.activity.render();
      if (render.find('.cp-voices').length) return;
      var box = $('<div class="cp-voices" style="margin:.6em 0 .2em;font-size:1.3em;line-height:1.35;text-shadow:0 1px 5px rgba(0,0,0,.95)"></div>');
      var anchor = render.find('.full-start-new__buttons, .full-start__buttons').first();
      if (anchor.length) anchor.before(box); else render.find('.full-start__body, .full-start-new__body').first().append(box);

      var ck = 'cp_voices_v2', key = media + ':' + id + kpq(), st = {};
      try {
        var all = JSON.parse(localStorage.getItem(ck) || '{}');
        if (all[key] && Date.now() - all[key].at < 6 * 3600 * 1000) { st = all[key].d || {}; paintVoices(box, st); }
      } catch (x) {}
      var save = function () {
        try {
          var all = JSON.parse(localStorage.getItem(ck) || '{}');
          all[key] = { at: Date.now(), d: st };
          var ks = Object.keys(all);
          if (ks.length > 80) ks.sort(function (a, b) { return all[a].at - all[b].at; }).slice(0, 20).forEach(function (k) { delete all[k]; });
          localStorage.setItem(ck, JSON.stringify(all));
        } catch (x) {}
      };
      var voiceParts = window.__kp_inactive ? ['anime', 'torrents', 'collaps'] : ['kinopub', 'anime', 'torrents', 'collaps'];
      if (window.__home_lift_enabled) voiceParts.push('lift');
      if (window.__home_teamplay_enabled) voiceParts.push('teamplay');
      voiceParts.forEach(function (part) {
        $.ajax({
          url: BASE + '/home/voices?media=' + media + '&tmdb=' + id + '&part=' + part + kpq() + maxhQ(), dataType: 'json', cache: false, timeout: 45000,
          success: function (d) {
            if (!d || !d[part]) return;
            st[part] = d[part];
            if (d[part + '_q'] !== undefined) st[part + '_q'] = d[part + '_q'];
            if (document.body.contains(box[0])) paintVoices(box, st);
            save();
          }
        });
      });
      box.data('homeRefreshVoices', function () {
        $.ajax({
          url: BASE + '/home/voices?media=' + media + '&tmdb=' + id + '&part=kinopub' + kpq() + maxhQ(), dataType: 'json', cache: false, timeout: 45000,
          success: function (d) {
            if (!d || !d.kinopub) return;
            st.kinopub = d.kinopub;
            if (d.kinopub_q !== undefined) st.kinopub_q = d.kinopub_q;
            if (document.body.contains(box[0])) paintVoices(box, st);
            save();
          }
        });
      });
    });
  }

  // ---------- меню «Источник» (кнопка «Смотреть»): под каждым источником — максимальное качество ----------
  var SRCQ = {};
  function srcKey() {
    try { var c = Lampa.Activity.active().card || {}; var m = (c.name || c.original_name || c.number_of_seasons || c.first_air_date) ? 'tv' : 'movie'; return m + ':' + c.id; } catch (e) { return ''; }
  }
  function qualityLabel(q, source) {
    if (q && q[source]) return q[source] === 'слоты воспроизведения заняты' ? q[source] : 'максимум: ' + q[source];
    if (q && q._done && q._done[source]) return 'качество не указано';
    return 'качество уточняется…';
  }
  function finishQuality(key, source, value) {
    if (!SRCQ[key]) SRCQ[key] = {};
    SRCQ[key][source] = value || '';
    if (!SRCQ[key]._done) SRCQ[key]._done = {};
    SRCQ[key]._done[source] = true;
    window.HomeKpQuality = window.HomeKpQuality || {};
    window.HomeKpQuality[key + ':' + source] = value || '';
    if (source === 'kinopub' || source === 'lift' || source === 'collaps' || source === 'teamplay') {
      if (source === 'teamplay' && value && value !== 'слоты воспроизведения заняты' && window.HomeTpMark)
        window.HomeTpMark(key, true, 0);
      var sLabel = source === 'lift' ? 'Lift' : source === 'collaps' ? 'Collaps' : source === 'teamplay' ? 'TV.TEAM' : 'Кинопаб';
      $(source === 'lift' ? '.view--lift span' : source === 'collaps' ? '.view--collaps span' : source === 'teamplay' ? '.view--teamplay span' : '.view--kinopub span').each(function () {
        var sp = $(this);
        if (srcKey() !== key) return;
        sp.text(value ? sLabel + ' · ' + value : sLabel + ' · качество не указано');
      });
    }
    $('.home-source-quality').each(function () {
      var e = $(this);
      if (e.attr('data-card') !== key || e.attr('data-source') !== source) return;
      e.text(value ? (value === 'слоты воспроизведения заняты' ? value : 'максимум: ' + value) : 'качество не указано');
    });
  }
  window.HomeKpRefreshCardMeta = function (media, id) {
    var key = media + ':' + id;
    if (srcKey() !== key) return;
    $.ajax({
      url: BASE + '/home/srcq?media=' + media + '&tmdb=' + id + '&part=kinopub' + kpq() + maxhQ(), dataType: 'json', cache: false, timeout: 45000,
      success: function (d) {
        if (srcKey() !== key) return;
        finishQuality(key, 'kinopub', d && d.kinopub);
      }
    });
    try {
      var render = Lampa.Activity.active().activity.render();
      var fn = render && render.find('.cp-voices').first().data('homeRefreshVoices');
      if (typeof fn === 'function') fn();
    } catch (x) {}
  };
  function hookSourceMenu() {
    if (!Lampa.Select || Lampa.Select.__sqWrapped) return;
    var orig = Lampa.Select.show;
    Lampa.Select.show = function (p) {
      try {
        var key=srcKey(), q=SRCQ[key]||{};
        if(p&&p.items)p.items.forEach(function(it){
          var btn=it.btn&&$(it.btn), source=btn&&btn.is('.view--kinopub')?'kinopub':btn&&btn.is('.view--torrent')?'torrents':btn&&btn.is('.view--anime')?'anime':btn&&btn.is('.view--lift')?'lift':btn&&btn.is('.view--collaps')?'collaps':btn&&btn.is('.view--teamplay')?'teamplay':null;
          if(!source)return;
          var label=String(qualityLabel(q, source)).replace(/[&<>"']/g,function(ch){return {'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[ch];});
          var original=String(it.subtitle||'').replace(/<span class="home-source-quality"[^>]*>[^<]*<\/span>(?:<br>)?/g,'');
          it.subtitle='<span class="home-source-quality" data-card="'+key+'" data-source="'+source+'">'+label+'</span>'+(original?'<br>'+original:'');
        });
      } catch (e) {}
      // меню «Еще» (три точки): добавляем «Избранное» — обычное избранное: добавили, и тайтл лежит там, пока не уберёте
      try {
        if (p && p.items && p.items.some(function (it) { var t = String(it.title || '').trim(); return t === 'Рекомендации' || t === 'Интересные факты'; }) && !p.__cpfav) {
          p.__cpfav = true;
          var card = Lampa.Activity.active().card;
          var prevCtl = 'full_start';
          try { prevCtl = Lampa.Controller.enabled().name || 'full_start'; } catch (x) {}
          var on = !!((Lampa.Favorite.check(card) || {}).book);
          p.items.unshift({ title: (on ? '✓ ' : '') + 'Избранное', subtitle: on ? 'лежит в избранном — нажмите, чтобы убрать' : 'добавить в избранное', cpfav: true });
          var os = p.onSelect;
          p.onSelect = function (it) {
            if (it && it.cpfav) {
              try { Lampa.Favorite.toggle('book', card); } catch (x) {}
              noty(on ? 'Убрано из избранного' : 'Добавлено в избранное');
              try { Lampa.Controller.toggle(prevCtl); } catch (x) {}
              return;
            }
            return os && os.apply(this, arguments);
          };
        }
      } catch (e) {}
      return orig.apply(this, arguments);
    };
    Lampa.Select.__sqWrapped = true;
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.data || !e.data.movie) return;
      var movie = e.data.movie;
      var media = (e.object && e.object.method) || (movie.name ? 'tv' : 'movie');
      var id = parseInt(movie.id, 10);
      if (!id || String(movie.id) !== String(id)) return;
      var key = media + ':' + id;
      var srcqParts = window.__kp_inactive ? ['anime', 'torrents', 'collaps'] : ['kinopub', 'anime', 'torrents', 'collaps'];
      if (window.__home_lift_enabled) srcqParts.push('lift');
      if (window.__home_teamplay_enabled) srcqParts.push('teamplay');
      srcqParts.forEach(function (part) {
        $.ajax({
          url: BASE + '/home/srcq?media=' + media + '&tmdb=' + id + '&part=' + part + kpq() + maxhQ(), dataType: 'json', cache: false,
          timeout: part === 'torrents' ? 12000 : 45000,
          success: function (d) { finishQuality(key, part, d && d[part]); },
          error: function () { finishQuality(key, part, ''); }
        });
      });
    });
  }

  // ---------- описание («Подробно») на карточке — всегда на чёрном фоне, чтобы читалось поверх обоев ----------
  function addMovieReset(render, movie, media) {
    if (!movie || media !== 'movie' || !/^[1-9]\d{0,11}$/.test(String(movie.id)) || (movie.source && movie.source !== 'tmdb')
        || !window.HomeUser || !HomeUser.owner || render.find('.home-movie-reset').length) return;
    var title = movie.original_title || movie.title;
    if (!title) return;
    var button = render.find('.full-start-new__buttons > .button--reaction, .full-start__buttons > .button--reaction').first();
    if (!button.length) return;
    // Keep the existing selector node so D-pad navigation stays in DOM order.
    button.off('hover:enter click').removeClass('button--reaction').addClass('home-movie-reset')
      .attr({ role: 'button', title: 'Сбросить просмотр', 'aria-label': 'Сбросить просмотр' })
      .empty().append($('<span>').text('Сброс'));
    var busy = false;
    button.on('hover:enter', function () {
      if (busy) return;
      var owner = HomeUser.owner;
      var previous = (Lampa.Controller.enabled() || {}).name || 'full_start';
      function back() { Lampa.Controller.toggle(previous); }
      Lampa.Select.show({
        title: 'Сбросить просмотр фильма?',
        items: [{ title: 'Отмена' }, { title: 'Сбросить', reset: true }],
        onBack: back,
        onSelect: function (choice) {
          back();
          if (!choice.reset || busy || HomeUser.owner !== owner) return;
          busy = true;
          var hash = String(Lampa.Utils.hash(title));
          $.ajax({
            url: BASE + '/home/tl/movie/reset?tmdb=' + movie.id + '&hash=' + encodeURIComponent(hash),
            type: 'POST', dataType: 'json', timeout: 12000,
            success: function (data) {
              if (!window.HomeUser || HomeUser.owner !== owner) return;
              if (!data || data.profile_id !== owner.profile.id || !data.updated || !Array.isArray(data.hashes))
                return noty('Не удалось подтвердить сброс');
              data.hashes.forEach(function (value) {
                var timeline = Lampa.Timeline.view(value);
                if (Number(timeline.updated || 0) > data.updated) return;
                Lampa.Timeline.update($.extend({}, timeline, { time: 0, duration: 0, percent: 0,
                  updated: data.updated, received: true }));
              });
              render.data('home-movie-reset-at', data.updated);
              render.find('.view--continue, .view--continue-better').remove();
              noty('Просмотр фильма сброшен');
            },
            error: function () { if (window.HomeUser && HomeUser.owner === owner) noty('Не удалось сбросить просмотр'); },
            complete: function () { busy = false; }
          });
        }
      });
    });
  }

  function hookDescr() {
    var st = document.createElement('style');
    st.textContent = '.cp-descr{background:#000 !important;border-radius:.5em;padding:.4em 1.1em .9em !important;margin-top:.8em}' +
      '.cp-descr .full-descr__text,.cp-descr .full-descr__details,.cp-descr .full-descr__line{color:#fff !important;opacity:1 !important}' +
      '.cp-descr .full-descr__line-name{color:#b0bec5 !important}' +
      // реакции — справа в строке оценок и статуса, мельче (только НЕ в compact-режиме)
      '.cp-react{margin:0 0 0 auto !important;width:auto !important;flex-wrap:nowrap !important;font-size:.78em !important;align-items:center}' +
      '.home-movie-reset{width:auto !important;padding:0 .55em;white-space:nowrap}' +
      '.home-movie-reset>span{display:inline !important;margin:0 !important}' +
      '.full-start-new__rate-line{align-items:center}' +
      // карточка фильма поднята к шапке: убираем пустое место сверху
      'body.cp-card .activity--active .scroll__content{padding-top:.5em !important}' +
      // название и год под выделенным постером — на чёрной плашке, чтобы читались поверх обоев
      '.card.focus .card__title,.card.focus .card__age{background:#000;color:#fff !important;opacity:1 !important;border-radius:.3em;padding:.15em .45em;margin-left:-.1em;text-shadow:none}' +
      // общие стили .cp-voices и .cp-continue-row (fallback без flex-gap для старых WebView)
      '.cp-voices-grid{display:grid;grid-template-columns:auto auto 1fr;column-gap:1.1em;row-gap:.25em;align-items:baseline}' +
      '.cp-v-name{color:#fff;font-weight:800;font-size:1.12em;white-space:nowrap}' +
      '.cp-v-q{white-space:nowrap}' +
      '.cp-v-t{min-width:0}' +
      '.cp-continue-row{display:flex;flex-wrap:nowrap;align-items:stretch;width:100%;margin-top:8px}' +
      '.cp-continue-row>.view--continue,.cp-continue-row>.view--continue-better{flex:1 1 0;min-width:0;width:auto !important;height:auto !important;max-height:none !important;min-height:3em !important;margin:0 !important;padding:9px 14px !important;box-sizing:border-box;text-align:center;display:flex !important;flex-direction:column !important;justify-content:center;align-items:center}' +
      '.cp-continue-row>.view--continue svg,.cp-continue-row>.view--continue-better svg{width:1.15em !important;height:1.15em !important;margin:0 0 4px 0 !important;flex-shrink:0}' +
      '.cp-continue-row>.view--continue-better{margin-left:12px !important}' +
      '.cp-cont-lbl{display:block;max-width:100%;white-space:nowrap;overflow:hidden;text-overflow:ellipsis;font-size:.9em;line-height:1.2}' +
      '.cont-note{font-size:.76em;opacity:.72;margin-top:2px;max-width:100%;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}' +
      // компактная 1-экранная карточка (работает и при dpr=1 1920px, и при dpr=2 960px на Android TV)
      '@media (min-width:700px) and (orientation:landscape){' +
      'body.cp-card .activity--active .scroll__content{padding-top:.15em !important}' +
      'body.cp-card .activity--active .scroll__body{padding-top:0 !important}' +
      '.cp-compact .full-start-new{min-height:0 !important;padding-top:0 !important;margin-top:0 !important}' +
      '.cp-compact .full-start-new__body{display:flex !important;align-items:flex-start !important;padding-top:.15em !important;padding-bottom:.4em !important}' +
      '.cp-compact .full-start-new__head{margin:0 0 .15em !important;font-size:.95em !important;opacity:.92}' +
      '.cp-compact .full-start-new__left{width:16.5em !important;flex-shrink:0 !important;margin-right:1.5em !important;padding:0 !important}' +
      '.cp-compact .full-start-new__poster{width:16em !important;height:24em !important;margin:0 !important}' +
      '.cp-compact .cp-left-meta{margin-top:.55em;width:16em;background:rgba(0,0,0,.62);border-radius:.45em;padding:.45em .55em;font-size:.92em;box-sizing:border-box}' +
      '.cp-compact .cp-left-meta .full-start-new__rate-line{margin:0 !important;flex-wrap:wrap !important;font-size:.88em !important}' +
      '.cp-compact .cp-left-meta .full-start-new__reactions{margin:.35em 0 0 0 !important;width:auto !important;flex-wrap:wrap !important;font-size:.78em !important}' +
      '.cp-compact .full-start-new__right{flex:1 !important;min-width:0 !important;padding-top:0 !important}' +
      '.cp-compact .full-start-new__title{font-size:2.15em !important;line-height:1.08 !important;margin:0 0 .2em !important;display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:2;overflow:hidden}' +
      '.cp-compact .full-start-new__tagline{font-size:1em !important;margin:0 0 .25em !important;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}' +
      '.cp-compact .full-start-new__details{font-size:1.06em !important;line-height:1.3 !important;margin:.2em 0 .15em !important;color:#fff !important;text-shadow:0 1px 4px rgba(0,0,0,.95)}' +
      '.cp-compact .cp-series-meta{color:#ffe082 !important;font-weight:700 !important}' +
      '.cp-compact .cp-series-schedule{font-size:1.02em !important;line-height:1.28 !important;margin:.1em 0 .35em !important;opacity:1 !important;color:#e0f2fe !important;text-shadow:0 1px 4px rgba(0,0,0,.95)}' +
      '.cp-compact .cp-inline-descr{margin:.2em 0 .45em !important;padding:.5em .75em !important;background:rgba(0,0,0,.66) !important;border-left:3px solid rgba(255,255,255,.35);border-radius:.4em;color:#f5f7fa !important;font-size:1.08em !important;line-height:1.35 !important}' +
      '.cp-compact .cp-inline-descr__t{display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:3;overflow:hidden;max-height:4.08em}' +
      '.cp-compact .cp-voices{margin:.2em 0 .45em !important;font-size:1.08em !important;line-height:1.32 !important;background:rgba(0,0,0,.68) !important;border-radius:.4em;padding:.45em .7em !important}' +
      '.cp-compact .cp-voices:empty{display:none !important;padding:0 !important;margin:0 !important;background:none !important}' +
      '.cp-compact .cp-voices-grid{grid-template-columns:7.4em 10.6em 1fr;column-gap:.75em;row-gap:.28em}' +
      '.cp-compact .cp-v-name{font-size:1em !important}' +
      '.cp-compact .cp-v-t{min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}' +
      '.cp-compact .full-start-new__buttons{margin-top:.35em !important;flex-wrap:wrap !important}' +
      '.cp-compact .full-start-new__buttons>.full-start__button{margin:0 .6em .35em 0 !important}' +
      '}';
    document.head.appendChild(st);
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.object) return;
      var movie = e.data && e.data.movie, media = e.object.method || (movie && movie.name ? 'tv' : 'movie');
      var render = e.object.activity.render();
      var useCompact = compactEnabled();
      if (useCompact) render.addClass('cp-compact');
      else render.removeClass('cp-compact');
      addMovieReset(render, movie, media);

      function applyCompact() {
        if (!useCompact || !render || !render.length) return;
        // 1) Краткое описание напрямую из e.data.movie.overview
        var ov = movie && movie.overview ? String(movie.overview).trim() : '';
        if (ov && !render.find('.cp-inline-descr').length) {
          var ovEl = $('<div class="cp-inline-descr"></div>').append($('<div class="cp-inline-descr__t"></div>').text(ov));
          var vBox = render.find('.cp-voices').first();
          if (vBox.length) vBox.before(ovEl);
          else {
            var btns = render.find('.full-start-new__buttons, .full-start__buttons').first();
            if (btns.length) btns.before(ovEl);
          }
        }
        // 2) Перенос неинтерактивных оценок и реакций под постер (строго без .selector)
        var left = render.find('.full-start-new__left').first();
        if (left.length) {
          var lm = left.find('.cp-left-meta').first();
          if (!lm.length) { lm = $('<div class="cp-left-meta"></div>'); left.append(lm); }
          var rl = render.find('.full-start-new__rate-line').first();
          if (rl.length && !rl.parent().is(lm) && !rl.find('.selector').length) lm.append(rl);
          var re = render.find('.full-start-new__reactions').first();
          if (re.length && !re.parent().is(lm) && !re.find('.selector').length) { re.removeClass('cp-react'); lm.append(re); }
        }
      }

      var obs = null, rafId = 0, busyObs = false;
      function runPass() {
        if (busyObs) return;
        busyObs = true;
        try {
          if (obs) obs.disconnect();
          render.find('.full-descr').each(function () { $(this).closest('.items-line').addClass('cp-descr'); });
          addMovieReset(render, movie, media);
          if (useCompact) applyCompact();
          else {
            var rl = render.find('.full-start-new__rate-line').first(), re = render.find('.full-start-new__reactions').first();
            if (rl.length && re.length && !re.parent().is(rl)) { re.addClass('cp-react'); rl.append(re); }
          }
          render.find('.button--book').remove();
          render.find('.button--subscribe').remove();
        } catch (x) {}
        finally {
          busyObs = false;
          if (obs && render[0] && document.body.contains(render[0])) {
            try { obs.observe(render[0], { childList: true, subtree: true }); } catch (x2) {}
          }
        }
      }

      runPass();
      if (typeof MutationObserver !== 'undefined' && render[0]) {
        obs = new MutationObserver(function () {
          if (rafId || busyObs) return;
          rafId = requestAnimationFrame(function () { rafId = 0; runPass(); });
        });
        try { obs.observe(render[0], { childList: true, subtree: true }); } catch (x) {}
      }
      var n = 0;
      var t = setInterval(function () {
        n++;
        runPass();
        if (!document.body.contains(render[0]) || (render.find('.cp-descr').length && n > 4) || n > 12) {
          clearInterval(t);
          if (!document.body.contains(render[0]) && obs) { obs.disconnect(); obs = null; }
        }
      }, 600);
      try {
        var act = e.object.activity;
        if (act && act.listener && act.listener.follow) {
          act.listener.follow('destroy', function () {
            clearInterval(t);
            if (rafId) { cancelAnimationFrame(rafId); rafId = 0; }
            if (obs) { obs.disconnect(); obs = null; }
          });
        }
      } catch (x) {}
    });
  }

  function hookCollaps() {
    function absUrl(u) {
      if (!u) return '';
      return /^https?:\/\//i.test(u) ? u : BASE + (u[0] === '/' ? u : '/' + u);
    }
    function playCollaps(movie, media, season, ep, ok, fail) {
      $.ajax({
        url: BASE + '/home/collaps/play?media=' + encodeURIComponent(media) + '&tmdb=' + movie.id + '&s=' + season + '&e=' + ep,
        dataType: 'json', cache: false, timeout: 15000,
        success: function (r) {
          if (!r || !r.ok || !r.url) { if (fail) fail('поток недоступен'); return; }
          var subs = (r.subtitles || []).map(function (s) { return { label: s.label || 'Sub', url: absUrl(s.url) }; });
          try {
            Lampa.Player.play({
              url: absUrl(r.url),
              title: r.title || movie.title || movie.name || '',
              subtitles: subs,
              season: media === 'tv' ? season : undefined,
              episode: media === 'tv' ? ep : undefined,
              timeline: r.hash ? { hash: r.hash } : undefined,
              card: movie,
              hs: { src: 'collaps', season: season, ep: ep }
            });
            if (ok) ok();
          } catch (ex) { if (fail) fail('ошибка плеера'); }
        },
        error: function () { if (fail) fail('нет связи с сервером'); }
      });
    }
    window.HomeSrc.collaps = {
      resume: function (rec, movie, media, ok, fail) {
        var s = media === 'tv' ? (rec.season || 1) : 0;
        var e = media === 'tv' ? (rec.ep || 1) : 1;
        playCollaps(movie, media, s, e, ok, fail);
      }
    };
    function openCollapsMenu(movie, media, data) {
      var prev = 'full_start';
      try { prev = Lampa.Controller.enabled().name || 'full_start'; } catch (x) {}
      if (media !== 'tv') {
        playCollaps(movie, 'movie', 0, 1);
        return;
      }
      var seasons = data.seasons || [];
      function showEpisodes(sObj) {
        var eps = (sObj.episodes || []).map(function (ep) {
          return { title: 'Серия ' + ep.n + (ep.title ? ' · ' + ep.title : ''), n: ep.n };
        });
        Lampa.Select.show({
          title: 'Collaps · Сезон ' + sObj.s,
          items: eps,
          onBack: function () { if (seasons.length > 1) showSeasons(); else Lampa.Controller.toggle(prev); },
          onSelect: function (epItem) {
            Lampa.Controller.toggle(prev);
            playCollaps(movie, 'tv', sObj.s, epItem.n);
          }
        });
      }
      function showSeasons() {
        var items = seasons.map(function (sObj) {
          return { title: 'Сезон ' + sObj.s + ' (' + ((sObj.episodes || []).length) + ' сер.)', sObj: sObj };
        });
        Lampa.Select.show({
          title: 'Collaps · Сезоны',
          items: items,
          onBack: function () { Lampa.Controller.toggle(prev); },
          onSelect: function (it) { showEpisodes(it.sObj); }
        });
      }
      if (seasons.length === 1) showEpisodes(seasons[0]);
      else if (seasons.length > 1) showSeasons();
    }
    Lampa.Listener.follow('full', function (e) {
      if (e.type !== 'complite' || !e.data || !e.data.movie) return;
      var movie = e.data.movie;
      var media = (e.object && e.object.method) || (movie.name ? 'tv' : 'movie');
      var id = parseInt(movie.id, 10);
      if (!id || String(movie.id) !== String(id)) return;
      var render = e.object.activity.render();
      $.ajax({
        url: BASE + '/home/collaps/resolve?media=' + encodeURIComponent(media) + '&tmdb=' + id,
        dataType: 'json', cache: false, timeout: 15000,
        success: function (d) {
          if (!d || !d.ok || !d.seasons || !d.seasons.length) return;
          if (!document.body.contains(render[0]) || render.find('.view--collaps').length) return;
          var known = window.HomeKpQuality && window.HomeKpQuality[media + ':' + id + ':collaps'];
          var caption = known ? 'Collaps · ' + known : 'Collaps';
          var btn = $('<div class="full-start__button selector view--collaps">' +
            '<svg viewBox="0 0 24 24" width="24" height="24" fill="currentColor"><path d="M8 5v14l11-7z"/></svg>' +
            '<span></span></div>');
          btn.find('span').text(caption);
          btn.on('hover:enter', function () { openCollapsMenu(movie, media, d); });
          var after = render.find('.view--kinopub').first();
          if (!after.length) after = render.find('.view--torrent').first();
          if (after.length) after.after(btn); else render.find('.full-start__buttons, .buttons--container').first().append(btn);
          try { Lampa.Controller.collectionAppend(btn); } catch (x) {}
        }
      });
    });
  }

  function start() { resetFlush(); hookRecorder(); hookFull(); hookVoices(); hookSourceMenu(); hookDescr(); hookCollaps(); }
  if (window.appready) start();
  else Lampa.Listener.follow('app', function (e) { if (e.type === 'ready') start(); });
})();
