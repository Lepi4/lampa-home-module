// Called inside the success callback of the existing __home_prepare_progress.
window.__home_lift_before_native = function (data, next, fail) {
  if (data.home_source !== 'lift') return next();
  function valid() { return window.HomeLift && HomeLift.valid(data); }
  if (!valid()) return;
  var meta = JSON.parse(data.tl_meta)[0], r = meta.r, parts = String(meta.c).split('_');
  var maxH = 0;
  try { maxH = parseInt(localStorage.getItem('home_maxh_v1') || '0', 10) || 0; } catch (e) { }
  if (!maxH && data.max_height && data.max_height !== 1080) maxH = Number(data.max_height) || 0;
  var rawId = String(parts[0] || '');
  var isDirect = rawId.indexOf('lf') === 0;
  var vp9Hw = (window.AndroidJS && typeof AndroidJS.supportsHardwareVp9 === 'function') ? !!AndroidJS.supportsHardwareVp9() : true;
  var target = {
    media: parts[1],
    tmdb: isDirect ? 0 : (Number(rawId) || 0),
    item: isDirect ? (Number(rawId.slice(2)) || Number(r.item) || 0) : 0,
    season: r.season || 0, episode: r.ep || 0,
    binding_revision: r.binding_revision, max_height: maxH, vp9_hw: vp9Hw
  };
  var sent = false;
  function post(path, body, success) {
    var xhr = $.ajax({
      url: data.home_base + path, type: 'POST', data: JSON.stringify(body),
      contentType: 'application/json', dataType: 'json', timeout: 45000, cache: false,
      success: function (result) { if (valid()) success(result); },
      error: function () { if (valid()) fail('Не удалось подготовить видео Lift'); }
    });
    HomeLift.track(xhr);
  }
  post('/home/lift/position-context', target, function (context) {
    if (!valid()) return;
    function finish(decision) {
      if (!valid() || sent) return; sent = true;
      var age = data._resolved_at ? (Date.now() - Number(data._resolved_at)) : 999999;
      if (context.compatible && data.url && age >= 0 && age < 30000) {
        LiftFlow.position(data, decision);
        next();
        return;
      }
      var args = Object.assign({}, target, { voice_name: r.voice_name });
      post('/home/lift/resolve', args, function (fresh) {
        var check = {
          profileId: HomeUser.owner.profile.id, identity: meta.id, cardKey: meta.c,
          card: data.card, base: data.home_base, season: r.season, episode: r.ep
        };
        var packet;
        try { packet = LiftFlow.packet(check, fresh, fresh.selected_voice); }
        catch (e) { return fail('Lift: данные видео изменились'); }
        data.url = packet.url; data.headers = packet.headers;
        data.playlist[0].url = packet.url;
        data.home_mime = packet.home_mime;
        data.lift_protocol = packet.lift_protocol;
        data.lift_voice_name = packet.lift_voice_name;
        data.lift_audio_map = packet.lift_audio_map;
        data.max_height = packet.max_height;
        if (packet.lift_voice_rep) data.lift_voice_rep = packet.lift_voice_rep; else delete data.lift_voice_rep;
        if (packet.lift_video_formats) data.lift_video_formats = packet.lift_video_formats; else delete data.lift_video_formats;
        data.home_clock_ms = fresh.now;
        data._resolved_at = packet._resolved_at;
        window.__home_prepare_progress(data, function () {
          if (!valid()) return;
          LiftFlow.position(data, decision); next();
        }, fail);
      });
    }
    if (!(data.timeline.time > 0)) return finish('start_zero');
    if (context.compatible) return finish('resume');
    var time = Math.floor(data.timeline.time), label = Math.floor(time / 60) + ':' + ('0' + time % 60).slice(-2);
    Lampa.Select.show({
      title: 'Lift · Другая версия видео',
      items: [{ title: 'Продолжить с ' + label, decision: 'resume' }, { title: 'С начала', decision: 'start_zero' }],
      onSelect: function (it) { finish(it.decision); },
      onBack: function () { if (valid()) HomeLift.cancel(); }
    });
  });
};
