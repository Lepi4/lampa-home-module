(function () {
  'use strict';
  if (typeof window === 'undefined' || window.HomeThemes) return;

  var STORAGE_KEY = 'home_theme_v1';
  var THEMES = [
    { id: 'off', name: 'Выкл (классика)', mode: 'off' },
    { id: 'auto', name: 'Авто по сезону', mode: 'auto' },
    { id: 'christmas', name: 'Рождественские огни', mode: 'canvas', kind: 'snow', lights: true, frame: 'christmas' },
    { id: 'winter_snow', name: 'Тихий снегопад', mode: 'canvas', kind: 'snow', frame: 'winter_snow' },
    { id: 'frost_crystal', name: 'Ледяной иней', mode: 'css', frame: 'frost_crystal' },
    { id: 'aurora', name: 'Северное сияние', mode: 'css' },
    { id: 'cozy_fireplace', name: 'Уютный камин', mode: 'canvas', kind: 'ember' },
    { id: 'spring_leaves', name: 'Весенние листочки', mode: 'canvas', kind: 'leaf_spring', frame: 'spring_leaves' },
    { id: 'sakura', name: 'Цветение сакуры', mode: 'canvas', kind: 'sakura', frame: 'sakura' },
    { id: 'summer_glare', name: 'Солнечные блики', mode: 'canvas', kind: 'bokeh' },
    { id: 'fireflies', name: 'Светлячки', mode: 'canvas', kind: 'firefly' },
    { id: 'ocean_breeze', name: 'Морской бриз', mode: 'canvas', kind: 'bokeh_aqua' },
    { id: 'autumn_leaves', name: 'Золотой листопад', mode: 'canvas', kind: 'leaf_autumn', frame: 'autumn_leaves' },
    { id: 'rain_window', name: 'Утренний дождь', mode: 'canvas', kind: 'rain' },
    { id: 'mist', name: 'Осенний туман', mode: 'css' },
    { id: 'cinema_gold', name: 'Кинозал (золото)', mode: 'canvas', kind: 'dust_gold' },
    { id: 'starlight', name: 'Звёздное небо', mode: 'canvas', kind: 'star' },
    { id: 'neon_vapor', name: 'Неоновый нуар', mode: 'css' },
    { id: 'cyber_grid', name: 'Кибер-сетка', mode: 'css' },
    { id: 'velvet_minimal', name: 'Бархатный минимум', mode: 'css' }
  ];

  var BY_ID = {};
  for (var i = 0; i < THEMES.length; i++) BY_ID[THEMES[i].id] = THEMES[i];

  function normalize(id) {
    var s = String(id || '').trim().toLowerCase();
    return BY_ID[s] ? s : 'off';
  }

  function resolveSeason(dateObj) {
    var d = dateObj || new Date();
    var m = d.getMonth() + 1;
    var day = d.getDate();
    if ((m === 12 && day >= 15) || (m === 1 && day <= 10)) return 'christmas';
    if (m === 12 || m === 1 || m === 2) return 'winter_snow';
    if (m === 3 || m === 4) return 'sakura';
    if (m === 5) return 'spring_leaves';
    if (m >= 6 && m <= 8) return 'summer_glare';
    if (m === 9 || m === 10) return 'autumn_leaves';
    return 'mist';
  }

  function reducedMotion() {
    try { return !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches); } catch (e) { return false; }
  }

  var state = {
    selected: 'off',
    effective: 'off',
    canvas: null,
    ctx: null,
    raf: 0,
    lastTs: 0,
    slowCount: 0,
    degraded: false,
    pausedPlayerEvent: false,
    pausedPlayerCtrl: false,
    pausedHidden: false,
    lifecycleHookedLampa: false,
    spec: null,
    w: 0,
    h: 0,
    particles: [],
    bgEl: null,
    styleEl: null
  };

  var BASE_CSS = ''
    + '#home-theme-fx{position:fixed;top:0;left:0;width:100%;height:100%;pointer-events:none;z-index:5;opacity:1;}'
    + '#home-theme-bg{position:fixed;top:0;left:0;right:0;bottom:0;pointer-events:none;z-index:4;}'
    + '#home-theme-garland{position:fixed;top:0;left:0;right:0;height:14px;pointer-events:none;z-index:6;opacity:.45;'
    + 'background-image:radial-gradient(circle 3px at 24px 6px,rgba(255,210,120,.95),transparent 70%),'
    + 'radial-gradient(circle 3px at 72px 8px,rgba(255,110,110,.9),transparent 70%),'
    + 'radial-gradient(circle 3px at 120px 6px,rgba(120,220,160,.9),transparent 70%),'
    + 'radial-gradient(circle 3px at 168px 8px,rgba(130,190,255,.9),transparent 70%);'
    + 'background-size:192px 14px;background-repeat:repeat-x;}'
    + 'html[data-home-theme="aurora"] #home-theme-bg{background:linear-gradient(125deg,rgba(40,210,160,.08),rgba(80,140,255,.07) 45%,rgba(160,90,255,.06) 80%,transparent);height:42%;bottom:auto;}'
    + 'html[data-home-theme="mist"] #home-theme-bg{background:linear-gradient(to top,rgba(180,195,210,.09),transparent);height:38%;top:auto;}'
    + 'html[data-home-theme="neon_vapor"] #home-theme-bg{background:radial-gradient(ellipse at 12% 18%,rgba(255,60,180,.07),transparent 45%),radial-gradient(ellipse at 88% 82%,rgba(40,220,255,.07),transparent 45%);}'
    + 'html[data-home-theme="cyber_grid"] #home-theme-bg{height:32%;top:auto;opacity:.2;background-image:linear-gradient(rgba(0,220,255,.22) 1px,transparent 1px),linear-gradient(90deg,rgba(0,220,255,.18) 1px,transparent 1px);background-size:48px 48px;}'
    + 'html[data-home-theme="velvet_minimal"] #home-theme-bg{box-shadow:inset 0 0 140px rgba(0,0,0,.52);}'
    + 'html[data-home-theme="frost_crystal"] #home-theme-bg{box-shadow:inset 0 0 110px rgba(170,220,255,.12);}'
    + 'html[data-home-theme="christmas"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(255,215,120,.85),0 0 18px rgba(255,110,110,.35) !important;}'
    + 'html[data-home-theme="winter_snow"] .card.focus .card__view,html[data-home-theme="frost_crystal"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(190,230,255,.88),0 0 18px rgba(130,200,255,.32) !important;}'
    + 'html[data-home-theme="sakura"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(255,180,210,.88),0 0 18px rgba(255,140,185,.32) !important;}'
    + 'html[data-home-theme="spring_leaves"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(155,225,130,.88),0 0 16px rgba(110,200,90,.28) !important;}'
    + 'html[data-home-theme="autumn_leaves"] .card.focus .card__view,html[data-home-theme="cozy_fireplace"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(255,175,90,.88),0 0 18px rgba(235,115,40,.3) !important;}'
    + 'html[data-home-theme="cinema_gold"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(245,205,110,.9),0 0 18px rgba(245,205,110,.28) !important;}'
    + 'html[data-home-theme="neon_vapor"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(255,90,200,.9),0 0 18px rgba(40,220,255,.35) !important;}'
    + 'html[data-home-theme="cyber_grid"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(40,230,255,.9),0 0 16px rgba(40,230,255,.3) !important;}'
    + 'html[data-home-theme="ocean_breeze"] .card.focus .card__view{box-shadow:0 0 0 2px rgba(80,220,220,.88),0 0 16px rgba(50,180,200,.3) !important;}';

  function ensureStyle() {
    if (state.styleEl || !document.head) return;
    var s = document.createElement('style');
    s.id = 'home-themes-css';
    s.textContent = BASE_CSS;
    document.head.appendChild(s);
    state.styleEl = s;
  }

  function removeGarland() {
    var g = document.getElementById('home-theme-garland');
    if (g && g.parentNode) g.parentNode.removeChild(g);
  }

  function removeFrame() {
    if (state.bgEl && state.bgEl.parentNode) state.bgEl.parentNode.removeChild(state.bgEl);
    state.bgEl = null;
  }

  function stopLoop() {
    if (state.raf) {
      cancelAnimationFrame(state.raf);
      state.raf = 0;
    }
    state.lastTs = 0;
  }

  function removeCanvas() {
    stopLoop();
    if (state.canvas && state.canvas.parentNode) state.canvas.parentNode.removeChild(state.canvas);
    state.canvas = null;
    state.ctx = null;
    state.particles = [];
  }

  function spawnParticle(kind, w, h, randomY) {
    var edge = Math.random() < 0.75;
    var x = edge ? (Math.random() < 0.5 ? Math.random() * w * 0.24 : w * (0.76 + Math.random() * 0.24)) : Math.random() * w;
    var y = randomY ? Math.random() * h : (kind === 'ember' || kind === 'bokeh' || kind === 'bokeh_aqua' || kind === 'firefly' ? h + 8 : -8);
    var p = { x: x, y: y, r: 2 + Math.random() * 2.8, vx: (Math.random() - 0.5) * 0.35, vy: 0.35 + Math.random() * 0.6, a: 0.18 + Math.random() * 0.2, ph: Math.random() * 6.28 };
    if (kind === 'rain') { p.vx = -0.3; p.vy = 4.2 + Math.random() * 2.2; p.r = 10 + Math.random() * 8; p.a = 0.16 + Math.random() * 0.14; }
    else if (kind === 'ember') { p.vy = -(0.4 + Math.random() * 0.5); p.r = 1.6 + Math.random() * 2.2; p.a = 0.22 + Math.random() * 0.2; }
    else if (kind === 'bokeh' || kind === 'bokeh_aqua') { p.vy = -(0.12 + Math.random() * 0.2); p.r = 12 + Math.random() * 20; p.a = 0.06 + Math.random() * 0.07; }
    else if (kind === 'firefly' || kind === 'star' || kind === 'dust_gold') { p.vy = (Math.random() - 0.5) * 0.2; p.r = 1.5 + Math.random() * 2.1; p.a = 0.2 + Math.random() * 0.22; }
    else if (kind === 'sakura' || kind === 'leaf_spring' || kind === 'leaf_autumn') { p.vx = 0.25 + (Math.random() - 0.5) * 0.4; p.vy = 0.45 + Math.random() * 0.5; p.r = 3.5 + Math.random() * 3.5; p.a = 0.22 + Math.random() * 0.18; }
    return p;
  }

  function tick(ts) {
    if (!state.canvas || !state.ctx || state.pausedHidden || state.pausedPlayerEvent || state.pausedPlayerCtrl || state.degraded) {
      state.raf = 0;
      return;
    }
    var ctx = state.ctx, w = state.w, h = state.h, spec = state.spec || { kind: 'snow' };
    if (!state.lastTs) state.lastTs = ts;
    var dt = ts - state.lastTs;
    if (dt < 55) { state.raf = requestAnimationFrame(tick); return; }
    if (dt > 120) {
      state.slowCount++;
      if (state.slowCount >= 5) { state.degraded = true; removeCanvas(); return; }
    } else state.slowCount = 0;
    state.lastTs = ts;
    ctx.clearRect(0, 0, w, h);
    var k = spec.kind;
    for (var i = 0; i < state.particles.length; i++) {
      var p = state.particles[i];
      p.ph += 0.04;
      p.x += p.vx + (k === 'rain' ? 0 : Math.sin(p.ph) * 0.22);
      p.y += p.vy;
      if (p.y > h + 24 || p.y < -28 || p.x < -30 || p.x > w + 30) {
        state.particles[i] = spawnParticle(k, w, h, false);
        p = state.particles[i];
      }
      var alpha = (k === 'firefly' || k === 'star') ? p.a * (0.45 + 0.55 * Math.abs(Math.sin(p.ph))) : p.a;
      if (k === 'snow') {
        ctx.fillStyle = 'rgba(240,248,255,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'ember') {
        ctx.fillStyle = 'rgba(255,155,60,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'bokeh') {
        ctx.fillStyle = 'rgba(255,220,130,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'bokeh_aqua') {
        ctx.fillStyle = 'rgba(110,235,235,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'firefly') {
        ctx.fillStyle = 'rgba(220,255,120,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'dust_gold') {
        ctx.fillStyle = 'rgba(255,215,125,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'star') {
        ctx.fillStyle = 'rgba(230,240,255,' + alpha.toFixed(3) + ')';
        ctx.beginPath(); ctx.arc(p.x, p.y, p.r, 0, 6.283); ctx.fill();
      } else if (k === 'rain') {
        ctx.strokeStyle = 'rgba(180,215,245,' + alpha.toFixed(3) + ')';
        ctx.lineWidth = 1;
        ctx.beginPath(); ctx.moveTo(p.x, p.y); ctx.lineTo(p.x - 2, p.y + p.r); ctx.stroke();
      } else if (k === 'sakura' || k === 'leaf_spring' || k === 'leaf_autumn') {
        ctx.fillStyle = k === 'sakura' ? ('rgba(255,185,210,' + alpha.toFixed(3) + ')')
          : k === 'leaf_spring' ? ('rgba(145,220,120,' + alpha.toFixed(3) + ')')
          : ('rgba(240,145,65,' + alpha.toFixed(3) + ')');
        ctx.save(); ctx.translate(p.x, p.y); ctx.rotate(p.ph * 0.6);
        ctx.beginPath(); ctx.ellipse(0, 0, p.r, p.r * 0.52, 0, 0, 6.283); ctx.fill(); ctx.restore();
      }
    }
    state.raf = requestAnimationFrame(tick);
  }

  function startCanvas(spec) {
    removeCanvas();
    if (!document.body || reducedMotion() || state.degraded) return;
    var c = document.createElement('canvas');
    c.id = 'home-theme-fx';
    var w = Math.max(320, Math.round((window.innerWidth || 1280) * 0.5));
    var h = Math.max(180, Math.round((window.innerHeight || 720) * 0.5));
    c.width = w; c.height = h;
    document.body.appendChild(c);
    var ctx = c.getContext('2d');
    if (!ctx) { c.parentNode && c.parentNode.removeChild(c); return; }
    state.canvas = c; state.ctx = ctx; state.spec = spec; state.w = w; state.h = h;
    var count = spec.kind === 'bokeh' || spec.kind === 'bokeh_aqua' ? 12 : (spec.kind === 'rain' ? 24 : 20);
    state.particles = [];
    for (var i = 0; i < count; i++) state.particles.push(spawnParticle(spec.kind, w, h, true));
    state.slowCount = 0;
    state.lastTs = 0;
    state.raf = requestAnimationFrame(tick);
  }

  function syncPause() {
    if (!state.canvas) return;
    if (state.pausedHidden || state.pausedPlayerEvent || state.pausedPlayerCtrl) {
      state.canvas.style.display = 'none';
      stopLoop();
    } else if (!state.degraded) {
      state.canvas.style.display = 'block';
      if (!state.raf) { state.lastTs = 0; state.raf = requestAnimationFrame(tick); }
    }
  }

  function apply(themeId, persist) {
    var clean = normalize(themeId);
    var eff = clean === 'off' ? 'off' : (clean === 'auto' ? resolveSeason(new Date()) : clean);
    var spec = BY_ID[eff] || BY_ID.off;
    if (clean === state.selected && eff === state.effective && ((!persist && state.degraded) || spec.mode !== 'canvas' || state.canvas)) {
      return eff;
    }
    state.selected = clean;
    if (persist) {
      try { localStorage.setItem(STORAGE_KEY, clean); } catch (e) {}
    }
    removeCanvas();
    removeGarland();
    removeFrame();
    state.degraded = false;
    var root = document.documentElement;
    if (clean === 'off') {
      state.effective = 'off';
      if (root) root.removeAttribute('data-home-theme');
      return 'off';
    }
    ensureStyle();
    state.effective = eff;
    if (root) root.setAttribute('data-home-theme', eff);
    if (spec.mode === 'css' && document.body) {
      var bg = document.createElement('div');
      bg.id = 'home-theme-bg';
      bg.setAttribute('aria-hidden', 'true');
      document.body.appendChild(bg);
      state.bgEl = bg;
    }
    if (spec.lights && document.body) {
      var g = document.createElement('div');
      g.id = 'home-theme-garland';
      g.setAttribute('aria-hidden', 'true');
      document.body.appendChild(g);
    }
    if (spec.mode === 'canvas') startCanvas(spec);
    syncPause();
    return eff;
  }

  function readStored() {
    try { return normalize(localStorage.getItem(STORAGE_KEY) || 'off'); } catch (e) { return 'off'; }
  }

  function hookLampaListeners() {
    if (!window.Lampa) return;
    try {
      if (!state.hookedPlayer && Lampa.Player && Lampa.Player.listener && Lampa.Player.listener.follow) {
        Lampa.Player.listener.follow('start', function () { state.pausedPlayerEvent = true; syncPause(); });
        Lampa.Player.listener.follow('destroy', function () { state.pausedPlayerEvent = false; syncPause(); });
        state.hookedPlayer = true;
      }
    } catch (e) {}
    try {
      if (!state.hookedCtrl && Lampa.Controller && Lampa.Controller.listener && Lampa.Controller.listener.follow) {
        Lampa.Controller.listener.follow('toggle', function (e) {
          var name = e && e.name ? String(e.name) : '';
          var inPlayer = name.indexOf('player') === 0;
          state.pausedPlayerCtrl = inPlayer;
          if (!inPlayer && (name === 'content' || name === 'full_start' || name === 'main' || name === 'menu')) {
            var stillOpen = false;
            try { stillOpen = !!(Lampa.Player && typeof Lampa.Player.opened === 'function' && Lampa.Player.opened()); } catch (err) {}
            if (!stillOpen) state.pausedPlayerEvent = false;
          }
          syncPause();
        });
        state.hookedCtrl = true;
      }
    } catch (e) {}
    state.lifecycleHookedLampa = !!(state.hookedPlayer && state.hookedCtrl);
  }

  function hookLifecycle() {
    document.addEventListener('visibilitychange', function () {
      state.pausedHidden = !!document.hidden;
      syncPause();
    });
    hookLampaListeners();
    try {
      if (!state.lifecycleHookedLampa && window.Lampa && Lampa.Listener && Lampa.Listener.follow) {
        Lampa.Listener.follow('app', function (e) { if (e && e.type === 'ready') hookLampaListeners(); });
      }
    } catch (e) {}
  }

  window.HomeThemes = {
    STORAGE_KEY: STORAGE_KEY,
    list: function () { return THEMES.slice(); },
    normalize: normalize,
    resolveSeason: resolveSeason,
    apply: apply,
    current: function () { return { selected: state.selected, effective: state.effective }; }
  };

  function init() {
    hookLifecycle();
    apply(readStored(), false);
  }
  if (document.body) init();
  else document.addEventListener('DOMContentLoaded', init);
})();
