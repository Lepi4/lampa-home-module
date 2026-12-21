(function () {
  'use strict';
  if (typeof window === 'undefined' || window.HomeThemes) return;

  var STORAGE_KEY = 'home_theme_v1';
  var FX_KEY = 'home_theme_fx_v1';
  var THEMES = [
    { id: 'off', name: 'Выкл (классика)', mode: 'off' },
    { id: 'auto', name: 'Авто по сезону', mode: 'auto' },
    { id: 'christmas', name: 'Рождественские огни', mode: 'canvas', kind: 'snow', lights: true, frame: 'christmas' },
    { id: 'winter_snow', name: 'Тихий снегопад', mode: 'canvas', kind: 'snow', frame: 'winter_snow' },
    { id: 'frost_crystal', name: 'Ледяной иней', mode: 'css', frame: 'frost_crystal' },
    { id: 'aurora', name: 'Северное сияние', mode: 'css', frame: 'aurora' },
    { id: 'cozy_fireplace', name: 'Уютный камин', mode: 'canvas', kind: 'ember', frame: 'cozy_fireplace' },
    { id: 'spring_leaves', name: 'Весенние листочки', mode: 'canvas', kind: 'leaf_spring', frame: 'spring_leaves' },
    { id: 'sakura', name: 'Цветение сакуры', mode: 'canvas', kind: 'sakura', frame: 'sakura' },
    { id: 'summer_glare', name: 'Солнечные блики', mode: 'canvas', kind: 'bokeh', frame: 'summer_glare' },
    { id: 'fireflies', name: 'Светлячки', mode: 'canvas', kind: 'firefly', frame: 'fireflies' },
    { id: 'ocean_breeze', name: 'Морской бриз', mode: 'canvas', kind: 'bokeh_aqua', frame: 'ocean_breeze' },
    { id: 'autumn_leaves', name: 'Золотой листопад', mode: 'canvas', kind: 'leaf_autumn', frame: 'autumn_leaves' },
    { id: 'rain_window', name: 'Утренний дождь', mode: 'canvas', kind: 'rain', frame: 'rain_window' },
    { id: 'mist', name: 'Осенний туман', mode: 'css', frame: 'mist' },
    { id: 'cinema_gold', name: 'Кинозал (золото)', mode: 'canvas', kind: 'dust_gold', frame: 'cinema_gold' },
    { id: 'starlight', name: 'Звёздное небо', mode: 'canvas', kind: 'star', frame: 'starlight' },
    { id: 'neon_vapor', name: 'Неоновый нуар', mode: 'css', frame: 'neon_vapor' },
    { id: 'cyber_grid', name: 'Кибер-сетка', mode: 'css', frame: 'cyber_grid' },
    { id: 'velvet_minimal', name: 'Бархатный минимум', mode: 'css', frame: 'velvet_minimal' }
  ];

  var BY_ID = {};
  for (var i = 0; i < THEMES.length; i++) BY_ID[THEMES[i].id] = THEMES[i];

  function normalize(id) {
    var s = String(id || '').trim().toLowerCase();
    return BY_ID[s] ? s : 'off';
  }

  function normalizeFx(mode) {
    var s = String(mode || '').trim().toLowerCase();
    if (s === 'on' || s === 'off' || s === 'auto') return s;
    return 'auto';
  }

  function readFxStored() {
    try { return normalizeFx(localStorage.getItem(FX_KEY) || 'auto'); } catch (e) { return 'auto'; }
  }

  function isLowEndDevice() {
    try {
      var cores = Number(navigator.hardwareConcurrency || 0);
      var mem = Number(navigator.deviceMemory || 0);
      if (cores > 0 && cores <= 4) return true;
      if (mem > 0 && mem <= 4) return true;
    } catch (e) {}
    return false;
  }

  function shouldAnimateFx(fxMode) {
    var m = normalizeFx(fxMode);
    if (m === 'off') return false;
    if (m === 'on') return !reducedMotion();
    return !reducedMotion() && !isLowEndDevice();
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

  function svgUri(svg) {
    return 'url("data:image/svg+xml;charset=utf-8,' + encodeURIComponent(svg) + '")';
  }

  // Inline path-only SVGs (zero <filter>, zero blur, lightweight on TV WebView)
  var SVG_CHRISTMAS_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 0 H200 V14 C180 24 166 10 144 20 C122 29 108 11 82 22 C58 31 38 11 16 20 L0 14 Z" fill="rgba(244,250,255,0.92)"/>'
    + '<path d="M0 0 H200 V8 C176 16 154 5 130 13 C106 20 84 6 58 14 C36 20 18 8 0 11 Z" fill="rgba(210,235,255,0.65)"/>'
    + '<path d="M2 272 C14 268 24 276 34 294 C18 292 8 286 2 272 Z" fill="rgba(34,118,58,0.92)"/>'
    + '<path d="M6 294 C14 282 24 276 36 272" stroke="rgba(26,90,44,0.95)" stroke-width="2" fill="none"/>'
    + '<path d="M18 296 C26 286 38 284 52 290 C38 296 28 298 18 296 Z" fill="rgba(42,138,68,0.88)"/>'
    + '<circle cx="15" cy="285" r="4.5" fill="#e53935"/>'
    + '<circle cx="22" cy="289" r="4" fill="#ff5252"/>'
    + '<circle cx="19" cy="281" r="3.6" fill="#c62828"/>'
    + '<circle cx="14" cy="283.5" r="1.2" fill="rgba(255,255,255,0.85)"/>'
    + '</svg>'
  );

  var SVG_SNOW_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 0 H200 V12 C182 22 168 8 148 18 C126 27 110 9 86 20 C62 29 42 9 18 18 L0 12 Z" fill="rgba(235,246,255,0.88)"/>'
    + '<path d="M26 15 L30 34 L34 15 Z M68 18 L71 31 L74 16 Z M142 15 L146 36 L150 14 Z M174 13 L177 27 L180 12 Z" fill="rgba(205,235,255,0.72)"/>'
    + '</svg>'
  );

  var SVG_FROST_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 0 L48 0 L0 56 Z M200 0 L152 0 L200 56 Z M0 300 L42 300 L0 250 Z M200 300 L158 300 L200 250 Z" fill="rgba(185,228,255,0.22)"/>'
    + '<path d="M8 8 L30 8 M8 8 L8 34 M8 8 L26 26 M192 8 L170 8 M192 8 L192 34 M192 8 L174 26 M8 292 L30 292 M8 292 L8 266 M192 292 L170 292 M192 292 L192 266" stroke="rgba(215,242,255,0.75)" stroke-width="2" fill="none"/>'
    + '</svg>'
  );

  var SVG_SAKURA_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 32 Q36 22 72 4" stroke="rgba(105,62,74,0.8)" stroke-width="2.5" fill="none"/>'
    + '<circle cx="16" cy="24" r="7" fill="rgba(255,182,208,0.88)"/><circle cx="16" cy="24" r="2.2" fill="rgba(255,235,170,0.9)"/>'
    + '<circle cx="38" cy="18" r="6" fill="rgba(255,198,220,0.86)"/><circle cx="38" cy="18" r="1.8" fill="rgba(255,235,170,0.9)"/>'
    + '<circle cx="58" cy="10" r="5" fill="rgba(255,170,200,0.85)"/>'
    + '</svg>'
  );

  var SVG_SPRING_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 24 C16 10 34 10 46 18 C32 28 16 30 0 24 Z" fill="rgba(130,210,105,0.85)"/>'
    + '<path d="M22 10 C32 0 48 0 60 8 C46 18 32 18 22 10 Z" fill="rgba(165,230,120,0.82)"/>'
    + '<path d="M0 288 C14 274 30 276 42 290 C28 298 12 298 0 288 Z" fill="rgba(110,195,90,0.78)"/>'
    + '</svg>'
  );

  var SVG_AUTUMN_POSTER = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M0 24 C16 8 34 8 48 16 C32 28 14 30 0 24 Z" fill="rgba(235,130,45,0.88)"/>'
    + '<path d="M18 10 C30 0 46 0 60 8 C46 18 30 18 18 10 Z" fill="rgba(250,185,60,0.85)"/>'
    + '<path d="M0 288 C14 272 30 274 44 290 C28 298 12 298 0 288 Z" fill="rgba(205,78,42,0.82)"/>'
    + '</svg>'
  );

  var SVG_GOLD_CORNERS = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M6 26 V6 H28 M172 6 H194 V26 M6 274 V294 H28 M172 294 H194 V274" stroke="rgba(245,205,105,0.88)" stroke-width="2.5" fill="none"/>'
    + '<path d="M10 18 H18 V10 M182 10 V18 H190 M10 282 H18 V290 M182 290 V282 H190" stroke="rgba(255,230,150,0.6)" stroke-width="1.2" fill="none"/>'
    + '</svg>'
  );

  var SVG_NEON_CORNERS = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M4 28 V4 H32 M168 4 H196 V28" stroke="rgba(255,75,195,0.9)" stroke-width="2.6" fill="none"/>'
    + '<path d="M4 272 V296 H32 M168 296 H196 V272" stroke="rgba(45,230,255,0.9)" stroke-width="2.6" fill="none"/>'
    + '</svg>'
  );

  var SVG_CYBER_CORNERS = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 200 300" preserveAspectRatio="none">'
    + '<path d="M4 34 V4 H36 M164 4 H196 V34 M4 266 V296 H36 M164 296 H196 V266" stroke="rgba(45,230,255,0.9)" stroke-width="2.4" fill="none"/>'
    + '<path d="M4 12 H18 M182 288 H196" stroke="rgba(45,230,255,0.6)" stroke-width="1.4" fill="none"/>'
    + '</svg>'
  );

  // Hanging garland wire SVG (bulbs animated in 2 grouped CSS layers below)
  var SVG_GARLAND_WIRE = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 38" preserveAspectRatio="none">'
    + '<path d="M0 6 Q60 28 120 8 Q180 28 240 6" stroke="rgba(24,62,36,0.92)" stroke-width="2.4" fill="none"/>'
    + '<path d="M0 9 Q60 31 120 11 Q180 31 240 9" stroke="rgba(42,102,54,0.75)" stroke-width="1.4" fill="none"/>'
    + '<rect x="27" y="13" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '<rect x="57" y="19" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '<rect x="87" y="14" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '<rect x="147" y="14" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '<rect x="177" y="19" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '<rect x="207" y="13" width="6" height="5" rx="1" fill="#1f3b28"/>'
    + '</svg>'
  );

  var SVG_GARLAND_A = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 38">'
    + '<defs><radialGradient id="g"><stop offset="0%" stop-color="#ffe580" stop-opacity="1"/><stop offset="45%" stop-color="#ffb300" stop-opacity=".65"/><stop offset="100%" stop-color="#ffb300" stop-opacity="0"/></radialGradient>'
    + '<radialGradient id="r"><stop offset="0%" stop-color="#ff8a80" stop-opacity="1"/><stop offset="45%" stop-color="#e53935" stop-opacity=".65"/><stop offset="100%" stop-color="#e53935" stop-opacity="0"/></radialGradient></defs>'
    + '<circle cx="30" cy="23" r="12" fill="url(#g)"/><ellipse cx="30" cy="22" rx="3.4" ry="4.6" fill="#fff3b0"/>'
    + '<circle cx="90" cy="24" r="12" fill="url(#r)"/><ellipse cx="90" cy="23" rx="3.4" ry="4.6" fill="#ffcdd2"/>'
    + '<circle cx="180" cy="29" r="12" fill="url(#g)"/><ellipse cx="180" cy="28" rx="3.4" ry="4.6" fill="#fff3b0"/>'
    + '</svg>'
  );

  var SVG_GARLAND_B = svgUri(
    '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 240 38">'
    + '<defs><radialGradient id="e"><stop offset="0%" stop-color="#80ffb3" stop-opacity="1"/><stop offset="45%" stop-color="#00c853" stop-opacity=".65"/><stop offset="100%" stop-color="#00c853" stop-opacity="0"/></radialGradient>'
    + '<radialGradient id="b"><stop offset="0%" stop-color="#90e0ff" stop-opacity="1"/><stop offset="45%" stop-color="#29b6f6" stop-opacity=".65"/><stop offset="100%" stop-color="#29b6f6" stop-opacity="0"/></radialGradient></defs>'
    + '<circle cx="60" cy="29" r="12" fill="url(#e)"/><ellipse cx="60" cy="28" rx="3.4" ry="4.6" fill="#ccffe0"/>'
    + '<circle cx="150" cy="24" r="12" fill="url(#b)"/><ellipse cx="150" cy="23" rx="3.4" ry="4.6" fill="#e1f5fe"/>'
    + '<circle cx="210" cy="23" r="12" fill="url(#e)"/><ellipse cx="210" cy="22" rx="3.4" ry="4.6" fill="#ccffe0"/>'
    + '</svg>'
  );

  var state = {
    selected: 'off',
    effective: 'off',
    fxMode: 'auto',
    fxActive: false,
    canvas: null,
    ctx: null,
    timer: 0,
    lastTs: 0,
    slowWin: [],
    degraded: false,
    pausedPlayerEvent: false,
    pausedPlayerCtrl: false,
    pausedHidden: false,
    hookedPlayer: false,
    hookedCtrl: false,
    lifecycleHookedLampa: false,
    spec: null,
    w: 0,
    h: 0,
    particles: [],
    sprites: [],
    bgEl: null,
    garlandEl: null,
    styleEl: null
  };

  var BASE_CSS = ''
    + '@keyframes htTwinkleA{0%,100%{opacity:1}50%{opacity:.48}}'
    + '@keyframes htTwinkleB{0%,100%{opacity:.52}50%{opacity:1}}'
    + '#home-theme-fx{position:fixed;top:0;left:0;width:100%;height:100%;pointer-events:none;z-index:2;opacity:1;}'
    + '#home-theme-bg{position:fixed;top:0;left:0;right:0;bottom:0;pointer-events:none;z-index:0;}'
    + '#home-theme-garland{position:fixed;top:0;left:0;right:0;height:38px;pointer-events:none;z-index:1;opacity:.92;'
    + 'background-image:' + SVG_GARLAND_WIRE + ';background-size:240px 38px;background-repeat:repeat-x;}'
    + 'html[data-home-theme] #top{position:relative;z-index:8;}'
    + '#home-theme-garland .ht-ga,#home-theme-garland .ht-gb{position:absolute;top:0;left:0;right:0;bottom:0;background-size:240px 38px;background-repeat:repeat-x;}'
    + '#home-theme-garland .ht-ga{background-image:' + SVG_GARLAND_A + ';animation:htTwinkleA 2.8s ease-in-out infinite;}'
    + '#home-theme-garland .ht-gb{background-image:' + SVG_GARLAND_B + ';animation:htTwinkleB 3.3s ease-in-out infinite;}'
    + 'html[data-home-theme-fx="static"] #home-theme-garland .ht-ga,html[data-home-theme-fx="static"] #home-theme-garland .ht-gb{animation:none !important;}'
    // Keep all card badges strictly above z-index:2 poster decor (Lampa + APK shell)
    + 'html[data-home-theme] .card__kstack,html[data-home-theme] .card__vote,html[data-home-theme] .card__quality,html[data-home-theme] .card__type,html[data-home-theme] .cp-st,html[data-home-theme] .card .kstack,html[data-home-theme] .card .qtag,html[data-home-theme] .card .rate,html[data-home-theme] .card .badge{z-index:3 !important;}'
    // Background ambient layers per theme
    + 'html[data-home-theme="christmas"] #home-theme-bg{background:radial-gradient(ellipse at 50% -10%,rgba(255,210,125,.09),transparent 52%),radial-gradient(ellipse at 12% 100%,rgba(30,115,65,.09),transparent 42%),radial-gradient(ellipse at 88% 100%,rgba(190,45,45,.07),transparent 42%);}'
    + 'html[data-home-theme="winter_snow"] #home-theme-bg{background:linear-gradient(to bottom,rgba(190,225,255,.08),transparent 40%);}'
    + 'html[data-home-theme="aurora"] #home-theme-bg{background:linear-gradient(125deg,rgba(40,210,160,.14),rgba(80,140,255,.11) 45%,rgba(160,90,255,.10) 80%,transparent);height:48%;bottom:auto;}'
    + 'html[data-home-theme="mist"] #home-theme-bg{background:linear-gradient(to top,rgba(180,195,210,.14),transparent);height:42%;top:auto;}'
    + 'html[data-home-theme="summer_glare"] #home-theme-bg{background:linear-gradient(135deg,rgba(255,225,130,.12),rgba(255,200,90,.04) 36%,transparent 65%);}'
    + 'html[data-home-theme="cinema_gold"] #home-theme-bg{background:linear-gradient(135deg,rgba(255,215,115,.11),transparent 42%),radial-gradient(ellipse at 50% 100%,rgba(195,140,45,.09),transparent 45%);}'
    + 'html[data-home-theme="cozy_fireplace"] #home-theme-bg{background:radial-gradient(ellipse at 50% 105%,rgba(255,110,35,.16),transparent 52%);}'
    + 'html[data-home-theme="neon_vapor"] #home-theme-bg{background:radial-gradient(ellipse at 12% 18%,rgba(255,60,180,.13),transparent 48%),radial-gradient(ellipse at 88% 82%,rgba(40,220,255,.13),transparent 48%);}'
    + 'html[data-home-theme="cyber_grid"] #home-theme-bg{height:38%;top:auto;opacity:.28;background-image:linear-gradient(rgba(0,220,255,.32) 1px,transparent 1px),linear-gradient(90deg,rgba(0,220,255,.26) 1px,transparent 1px);background-size:48px 48px;}'
    + 'html[data-home-theme="velvet_minimal"] #home-theme-bg{background:radial-gradient(ellipse at 50% 50%,transparent 52%,rgba(0,0,0,.58) 100%);}'
    + 'html[data-home-theme="frost_crystal"] #home-theme-bg{background:radial-gradient(ellipse at 50% 50%,transparent 56%,rgba(170,225,255,.18) 100%);}'
    + 'html[data-home-theme="ocean_breeze"] #home-theme-bg{background:linear-gradient(to top,rgba(35,175,195,.12),transparent 45%);}'
    // Poster ::before overlay ONLY on focused card and detail poster (prevents GPU/OOM explosion on low-end TV boxes)
    + 'html[data-home-theme] .card.focus .card__view::before,html[data-home-theme] .full-start-new__poster::before,html[data-home-theme] .card.focus .pic::before{content:"";position:absolute;top:0;left:0;right:0;bottom:0;pointer-events:none;z-index:2;border-radius:inherit;background-size:100% 100%;background-repeat:no-repeat;}'
    + 'html[data-home-theme="christmas"] .card.focus .card__view::before,html[data-home-theme="christmas"] .full-start-new__poster::before,html[data-home-theme="christmas"] .card.focus .pic::before{background-image:' + SVG_CHRISTMAS_POSTER + ';}'
    + 'html[data-home-theme="winter_snow"] .card.focus .card__view::before,html[data-home-theme="winter_snow"] .full-start-new__poster::before,html[data-home-theme="winter_snow"] .card.focus .pic::before{background-image:' + SVG_SNOW_POSTER + ';}'
    + 'html[data-home-theme="frost_crystal"] .card.focus .card__view::before,html[data-home-theme="frost_crystal"] .full-start-new__poster::before,html[data-home-theme="frost_crystal"] .card.focus .pic::before{background-image:' + SVG_FROST_POSTER + ';}'
    + 'html[data-home-theme="sakura"] .card.focus .card__view::before,html[data-home-theme="sakura"] .full-start-new__poster::before,html[data-home-theme="sakura"] .card.focus .pic::before{background-image:' + SVG_SAKURA_POSTER + ';}'
    + 'html[data-home-theme="spring_leaves"] .card.focus .card__view::before,html[data-home-theme="spring_leaves"] .full-start-new__poster::before,html[data-home-theme="spring_leaves"] .card.focus .pic::before{background-image:' + SVG_SPRING_POSTER + ';}'
    + 'html[data-home-theme="autumn_leaves"] .card.focus .card__view::before,html[data-home-theme="autumn_leaves"] .full-start-new__poster::before,html[data-home-theme="autumn_leaves"] .card.focus .pic::before{background-image:' + SVG_AUTUMN_POSTER + ';}'
    + 'html[data-home-theme="cinema_gold"] .card.focus .card__view::before,html[data-home-theme="cinema_gold"] .full-start-new__poster::before,html[data-home-theme="cinema_gold"] .card.focus .pic::before{background-image:' + SVG_GOLD_CORNERS + ';}'
    + 'html[data-home-theme="neon_vapor"] .card.focus .card__view::before,html[data-home-theme="neon_vapor"] .full-start-new__poster::before,html[data-home-theme="neon_vapor"] .card.focus .pic::before{background-image:' + SVG_NEON_CORNERS + ';}'
    + 'html[data-home-theme="cyber_grid"] .card.focus .card__view::before,html[data-home-theme="cyber_grid"] .full-start-new__poster::before,html[data-home-theme="cyber_grid"] .card.focus .pic::before{background-image:' + SVG_CYBER_CORNERS + ';}'
    // Rich glow strictly on focused card and detail poster
    + 'html[data-home-theme="christmas"] .card.focus .card__view,html[data-home-theme="christmas"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(255,215,120,.9),0 0 20px rgba(229,57,53,.38) !important;}'
    + 'html[data-home-theme="winter_snow"] .card.focus .card__view,html[data-home-theme="frost_crystal"] .card.focus .card__view,html[data-home-theme="winter_snow"] .full-start-new__poster,html[data-home-theme="frost_crystal"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(195,232,255,.9),0 0 18px rgba(130,200,255,.34) !important;}'
    + 'html[data-home-theme="sakura"] .card.focus .card__view,html[data-home-theme="sakura"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(255,180,210,.9),0 0 18px rgba(255,140,185,.35) !important;}'
    + 'html[data-home-theme="spring_leaves"] .card.focus .card__view,html[data-home-theme="spring_leaves"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(155,225,130,.9),0 0 16px rgba(110,200,90,.30) !important;}'
    + 'html[data-home-theme="autumn_leaves"] .card.focus .card__view,html[data-home-theme="cozy_fireplace"] .card.focus .card__view,html[data-home-theme="autumn_leaves"] .full-start-new__poster,html[data-home-theme="cozy_fireplace"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(255,175,90,.9),0 0 18px rgba(235,115,40,.34) !important;}'
    + 'html[data-home-theme="cinema_gold"] .card.focus .card__view,html[data-home-theme="cinema_gold"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(245,205,110,.92),0 0 20px rgba(245,205,110,.32) !important;}'
    + 'html[data-home-theme="neon_vapor"] .card.focus .card__view,html[data-home-theme="neon_vapor"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(255,90,200,.92),0 0 18px rgba(40,220,255,.38) !important;}'
    + 'html[data-home-theme="cyber_grid"] .card.focus .card__view,html[data-home-theme="cyber_grid"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(40,230,255,.92),0 0 16px rgba(40,230,255,.34) !important;}'
    + 'html[data-home-theme="ocean_breeze"] .card.focus .card__view,html[data-home-theme="ocean_breeze"] .full-start-new__poster{box-shadow:0 0 0 2px rgba(80,220,220,.9),0 0 16px rgba(50,180,200,.32) !important;}';

  // ---- Offscreen pre-rendered sprite stamp cache (real shapes, zero plain bubbles!) ----
  function makeCanvas(sz) {
    var c = document.createElement('canvas');
    c.width = sz; c.height = sz;
    return c;
  }

  function buildSnowSprite(sz) {
    var c = makeCanvas(sz), ctx = c.getContext('2d');
    if (!ctx) return c;
    var r = sz * 0.42, cx = sz * 0.5, cy = sz * 0.5;
    ctx.translate(cx, cy);
    ctx.strokeStyle = 'rgba(242,249,255,0.96)';
    ctx.lineCap = 'round';
    ctx.lineWidth = Math.max(1.2, sz * 0.055);
    for (var i = 0; i < 6; i++) {
      ctx.save();
      ctx.rotate(i * Math.PI / 3);
      ctx.beginPath(); ctx.moveTo(0, 0); ctx.lineTo(0, -r); ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(0, -r * 0.55); ctx.lineTo(-r * 0.24, -r * 0.74);
      ctx.moveTo(0, -r * 0.55); ctx.lineTo(r * 0.24, -r * 0.74);
      ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(0, -r * 0.28); ctx.lineTo(-r * 0.16, -r * 0.42);
      ctx.moveTo(0, -r * 0.28); ctx.lineTo(r * 0.16, -r * 0.42);
      ctx.stroke();
      ctx.restore();
    }
    ctx.fillStyle = 'rgba(255,255,255,0.95)';
    ctx.beginPath(); ctx.arc(0, 0, Math.max(1.2, sz * 0.07), 0, 6.283); ctx.fill();
    return c;
  }

  function buildSakuraSprite(sz) {
    var c = makeCanvas(sz), ctx = c.getContext('2d');
    if (!ctx) return c;
    ctx.translate(sz * 0.5, sz * 0.5);
    var r = sz * 0.38;
    ctx.fillStyle = 'rgba(255,186,214,0.95)';
    ctx.beginPath();
    ctx.moveTo(0, r * 0.9);
    ctx.bezierCurveTo(-r * 0.95, r * 0.2, -r * 0.9, -r * 0.75, -r * 0.22, -r * 0.9);
    ctx.lineTo(0, -r * 0.62);
    ctx.lineTo(r * 0.22, -r * 0.9);
    ctx.bezierCurveTo(r * 0.9, -r * 0.75, r * 0.95, r * 0.2, 0, r * 0.9);
    ctx.fill();
    ctx.fillStyle = 'rgba(255,232,240,0.65)';
    ctx.beginPath(); ctx.ellipse(0, r * 0.25, r * 0.18, r * 0.42, 0, 0, 6.283); ctx.fill();
    return c;
  }

  function buildLeafSprite(sz, color, vein) {
    var c = makeCanvas(sz), ctx = c.getContext('2d');
    if (!ctx) return c;
    ctx.translate(sz * 0.5, sz * 0.5);
    var r = sz * 0.42;
    ctx.fillStyle = color;
    ctx.beginPath();
    ctx.moveTo(0, -r);
    ctx.bezierCurveTo(r * 0.72, -r * 0.35, r * 0.68, r * 0.45, 0, r);
    ctx.bezierCurveTo(-r * 0.68, r * 0.45, -r * 0.72, -r * 0.35, 0, -r);
    ctx.fill();
    ctx.strokeStyle = vein;
    ctx.lineWidth = 1.2;
    ctx.beginPath(); ctx.moveTo(0, -r * 0.85); ctx.lineTo(0, r * 0.95); ctx.stroke();
    return c;
  }

  function buildStarSprite(sz) {
    var c = makeCanvas(sz), ctx = c.getContext('2d');
    if (!ctx) return c;
    var r = sz * 0.45, ir = sz * 0.11;
    ctx.translate(sz * 0.5, sz * 0.5);
    ctx.fillStyle = 'rgba(240,248,255,0.96)';
    ctx.beginPath();
    for (var i = 0; i < 8; i++) {
      var rad = (i % 2 === 0) ? r : ir;
      var ang = i * Math.PI / 4;
      if (i === 0) ctx.moveTo(Math.cos(ang) * rad, Math.sin(ang) * rad);
      else ctx.lineTo(Math.cos(ang) * rad, Math.sin(ang) * rad);
    }
    ctx.closePath(); ctx.fill();
    return c;
  }

  function buildGlowSprite(sz, inner, outer) {
    var c = makeCanvas(sz), ctx = c.getContext('2d');
    if (!ctx) return c;
    var cx = sz * 0.5, g = ctx.createRadialGradient(cx, cx, 0, cx, cx, cx);
    g.addColorStop(0, inner);
    g.addColorStop(0.35, outer);
    g.addColorStop(1, 'rgba(0,0,0,0)');
    ctx.fillStyle = g;
    ctx.fillRect(0, 0, sz, sz);
    return c;
  }

  function buildSprites(kind) {
    if (kind === 'snow') return [buildSnowSprite(24), buildSnowSprite(32), buildSnowSprite(40)];
    if (kind === 'sakura') return [buildSakuraSprite(24), buildSakuraSprite(32)];
    if (kind === 'leaf_spring') return [buildLeafSprite(28, 'rgba(135,215,105,0.94)', 'rgba(65,130,45,0.7)'), buildLeafSprite(28, 'rgba(170,230,120,0.92)', 'rgba(85,150,55,0.65)')];
    if (kind === 'leaf_autumn') return [buildLeafSprite(30, 'rgba(240,145,45,0.94)', 'rgba(135,55,20,0.75)'), buildLeafSprite(30, 'rgba(215,78,45,0.92)', 'rgba(110,30,15,0.7)'), buildLeafSprite(28, 'rgba(248,196,65,0.92)', 'rgba(155,95,20,0.7)')];
    if (kind === 'star') return [buildStarSprite(20), buildStarSprite(28)];
    if (kind === 'ember') return [buildGlowSprite(24, 'rgba(255,235,170,0.95)', 'rgba(255,115,35,0.65)')];
    if (kind === 'firefly') return [buildGlowSprite(26, 'rgba(245,255,180,0.95)', 'rgba(180,235,65,0.55)')];
    if (kind === 'bokeh') return [buildGlowSprite(54, 'rgba(255,244,195,0.42)', 'rgba(255,210,110,0.18)')];
    if (kind === 'bokeh_aqua') return [buildGlowSprite(52, 'rgba(195,255,255,0.40)', 'rgba(65,215,220,0.18)')];
    if (kind === 'dust_gold') return [buildGlowSprite(20, 'rgba(255,240,180,0.95)', 'rgba(245,195,85,0.55)')];
    return [];
  }

  function ensureStyle() {
    if (state.styleEl || !document.head) return;
    var s = document.createElement('style');
    s.id = 'home-themes-css';
    s.textContent = BASE_CSS;
    document.head.appendChild(s);
    state.styleEl = s;
  }

  function removeGarland() {
    if (state.garlandEl && state.garlandEl.parentNode) state.garlandEl.parentNode.removeChild(state.garlandEl);
    state.garlandEl = null;
    var g = document.getElementById('home-theme-garland');
    if (g && g.parentNode) g.parentNode.removeChild(g);
  }

  function removeFrame() {
    if (state.bgEl && state.bgEl.parentNode) state.bgEl.parentNode.removeChild(state.bgEl);
    state.bgEl = null;
  }

  function removeStyle() {
    if (state.styleEl && state.styleEl.parentNode) state.styleEl.parentNode.removeChild(state.styleEl);
    state.styleEl = null;
    var el = document.getElementById('home-themes-css');
    if (el && el.parentNode) el.parentNode.removeChild(el);
  }

  function stopLoop() {
    if (state.timer) {
      clearTimeout(state.timer);
      state.timer = 0;
    }
    state.lastTs = 0;
  }

  function removeCanvas() {
    stopLoop();
    if (state.canvas && state.canvas.parentNode) state.canvas.parentNode.removeChild(state.canvas);
    state.canvas = null;
    state.ctx = null;
    state.particles = [];
    state.sprites = [];
    state.slowWin = [];
  }

  function resetParticle(p, kind, w, h, randomY, spriteCount) {
    var edge = Math.random() < 0.72;
    p.x = edge ? (Math.random() < 0.5 ? Math.random() * w * 0.28 : w * (0.72 + Math.random() * 0.28)) : Math.random() * w;
    p.y = randomY ? Math.random() * h : (kind === 'ember' || kind === 'bokeh' || kind === 'bokeh_aqua' || kind === 'firefly' ? h + 14 : -18);
    p.vx = (Math.random() - 0.5) * 0.35;
    p.vy = 0.38 + Math.random() * 0.55;
    p.a = 0.48 + Math.random() * 0.34;
    p.ph = Math.random() * 6.283;
    p.rot = Math.random() * 6.283;
    p.vr = (Math.random() - 0.5) * 0.03;
    p.si = spriteCount > 0 ? Math.floor(Math.random() * spriteCount) : 0;
    p.sc = 0.42 + Math.random() * 0.36;
    p.len = 9 + Math.random() * 8;
    if (kind === 'rain') { p.vx = -0.5; p.vy = 5.5 + Math.random() * 2.5; p.a = 0.28 + Math.random() * 0.22; }
    else if (kind === 'ember') { p.vy = -(0.45 + Math.random() * 0.55); p.a = 0.55 + Math.random() * 0.35; }
    else if (kind === 'bokeh' || kind === 'bokeh_aqua') { p.vy = -(0.14 + Math.random() * 0.18); p.a = 0.45 + Math.random() * 0.3; p.sc = 0.5 + Math.random() * 0.55; }
    else if (kind === 'firefly' || kind === 'star' || kind === 'dust_gold') { p.vy = (Math.random() - 0.5) * 0.18; p.a = 0.55 + Math.random() * 0.38; p.vr = (Math.random() - 0.5) * 0.015; }
    else if (kind === 'sakura' || kind === 'leaf_spring' || kind === 'leaf_autumn') { p.vx = 0.28 + (Math.random() - 0.5) * 0.35; p.vy = 0.42 + Math.random() * 0.48; p.a = 0.62 + Math.random() * 0.3; p.vr = (Math.random() - 0.5) * 0.045; }
    return p;
  }

  function scheduleTick() {
    if (state.timer || !state.canvas || !state.ctx || state.pausedHidden || state.pausedPlayerEvent || state.pausedPlayerCtrl || state.degraded) return;
    state.timer = setTimeout(tick, 66);
  }

  function tick() {
    state.timer = 0;
    if (!state.canvas || !state.ctx || state.pausedHidden || state.pausedPlayerEvent || state.pausedPlayerCtrl || state.degraded) return;
    var ts = Date.now();
    var ctx = state.ctx, w = state.w, h = state.h, spec = state.spec || { kind: 'snow' };
    if (state.lastTs) {
      var dt = ts - state.lastTs;
      state.slowWin.push(dt > 100 ? 1 : 0);
      if (state.slowWin.length > 10) state.slowWin.shift();
      var slowTotal = 0;
      for (var si = 0; si < state.slowWin.length; si++) slowTotal += state.slowWin[si];
      if (state.slowWin.length >= 10 && slowTotal >= 4) {
        state.degraded = true;
        removeCanvas();
        if (document.documentElement) document.documentElement.setAttribute('data-home-theme-fx', 'static');
        return;
      }
    }
    state.lastTs = ts;

    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.clearRect(0, 0, w, h);

    var k = spec.kind, sprites = state.sprites, slen = sprites.length;
    for (var i = 0; i < state.particles.length; i++) {
      var p = state.particles[i];
      p.ph += 0.055;
      p.rot += p.vr;
      p.x += p.vx + (k === 'rain' ? 0 : Math.sin(p.ph) * 0.25);
      p.y += p.vy;
      if (p.y > h + 24 || p.y < -28 || p.x < -28 || p.x > w + 28) {
        resetParticle(p, k, w, h, false, slen);
      }
      var alpha = (k === 'firefly' || k === 'star' || k === 'dust_gold')
        ? p.a * (0.35 + 0.65 * Math.abs(Math.sin(p.ph)))
        : p.a;
      ctx.globalAlpha = alpha;
      if (k === 'rain') {
        ctx.setTransform(1, 0, 0, 1, 0, 0);
        ctx.strokeStyle = 'rgba(185,220,250,0.9)';
        ctx.lineWidth = 1.2;
        ctx.beginPath(); ctx.moveTo(p.x, p.y); ctx.lineTo(p.x - 2, p.y + p.len); ctx.stroke();
      } else if (slen > 0) {
        var sp = sprites[p.si % slen];
        var drawSz = sp.width * p.sc;
        var half = drawSz * 0.5;
        var cs = Math.cos(p.rot), sn = Math.sin(p.rot);
        ctx.setTransform(cs, sn, -sn, cs, p.x, p.y);
        ctx.drawImage(sp, -half, -half, drawSz, drawSz);
      }
    }
    ctx.globalAlpha = 1;
    scheduleTick();
  }

  function startCanvas(spec) {
    removeCanvas();
    if (!document.body || !state.fxActive || state.degraded) return;
    var c = document.createElement('canvas');
    c.id = 'home-theme-fx';
    var iw = window.innerWidth || 1280, ih = window.innerHeight || 720;
    var scale = Math.min(1, 640 / Math.max(1, iw), 360 / Math.max(1, ih));
    var w = Math.max(320, Math.round(iw * scale));
    var h = Math.max(180, Math.round(ih * scale));
    c.width = w; c.height = h;
    document.body.appendChild(c);
    var ctx = c.getContext('2d');
    if (!ctx) { c.parentNode && c.parentNode.removeChild(c); return; }
    state.canvas = c; state.ctx = ctx; state.spec = spec; state.w = w; state.h = h;
    state.sprites = buildSprites(spec.kind);
    var count = spec.kind === 'bokeh' || spec.kind === 'bokeh_aqua' ? 10 : (spec.kind === 'rain' ? 20 : 18);
    state.particles = [];
    for (var i = 0; i < count; i++) state.particles.push(resetParticle({}, spec.kind, w, h, true, state.sprites.length));
    state.slowWin = [];
    state.lastTs = 0;
    scheduleTick();
  }

  function setAnimPaused(el, paused) {
    if (!el) return;
    el.style.display = paused ? 'none' : 'block';
    el.style.animationPlayState = paused ? 'paused' : 'running';
  }

  function syncPause() {
    var paused = !!(state.pausedHidden || state.pausedPlayerEvent || state.pausedPlayerCtrl);
    if (state.canvas) {
      if (paused) {
        state.canvas.style.display = 'none';
        stopLoop();
      } else if (!state.degraded && state.fxActive) {
        state.canvas.style.display = 'block';
        state.lastTs = 0;
        scheduleTick();
      }
    }
    setAnimPaused(state.garlandEl, paused);
    setAnimPaused(state.bgEl, paused);
  }

  function apply(themeId, persist, fxMode) {
    var clean = normalize(themeId);
    var cleanFx = fxMode != null ? normalizeFx(fxMode) : readFxStored();
    var eff = clean === 'off' ? 'off' : (clean === 'auto' ? resolveSeason(new Date()) : clean);
    var spec = BY_ID[eff] || BY_ID.off;
    var anim = clean !== 'off' && shouldAnimateFx(cleanFx);
    if (clean === state.selected && eff === state.effective && cleanFx === state.fxMode && anim === state.fxActive && ((!persist && state.degraded) || spec.mode !== 'canvas' || !anim || state.canvas)) {
      return eff;
    }
    state.selected = clean;
    state.fxMode = cleanFx;
    state.fxActive = anim;
    if (persist) {
      try { localStorage.setItem(STORAGE_KEY, clean); } catch (e) {}
      if (fxMode != null) try { localStorage.setItem(FX_KEY, cleanFx); } catch (e) {}
    }
    removeCanvas();
    removeGarland();
    removeFrame();
    state.degraded = false;
    var root = document.documentElement;
    if (clean === 'off') {
      state.effective = 'off';
      state.spec = null;
      state.w = 0;
      state.h = 0;
      removeStyle();
      if (root) {
        root.removeAttribute('data-home-theme');
        root.removeAttribute('data-home-theme-fx');
      }
      return 'off';
    }
    ensureStyle();
    state.effective = eff;
    state.spec = spec;
    if (root) {
      root.setAttribute('data-home-theme', eff);
      if (anim) root.removeAttribute('data-home-theme-fx');
      else root.setAttribute('data-home-theme-fx', 'static');
    }
    if (document.body) {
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
      var ga = document.createElement('div'); ga.className = 'ht-ga';
      var gb = document.createElement('div'); gb.className = 'ht-gb';
      g.appendChild(ga); g.appendChild(gb);
      document.body.appendChild(g);
      state.garlandEl = g;
    }
    if (spec.mode === 'canvas' && anim) startCanvas(spec);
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
    list: function () { return THEMES.slice(); },
    current: function () { return state.selected; },
    effective: function () { return state.effective; },
    fxMode: function () { return state.fxMode; },
    normalize: normalize,
    normalizeFx: normalizeFx,
    apply: function (id, persist, fxMode) { return apply(id, persist !== false, fxMode); },
    setFx: function (mode, persist) { return apply(state.selected, persist !== false, mode); },
    resolveSeason: resolveSeason
  };

  function boot() {
    hookLifecycle();
    apply(readStored(), false, readFxStored());
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', boot);
  else boot();
})();
