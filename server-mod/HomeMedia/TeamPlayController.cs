using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace HomeMedia;

public class TeamPlayController : BaseController
{
    static ContentResult J(object value, int code = 200)
        => new() { Content = JsonConvert.SerializeObject(value), ContentType = "application/json; charset=utf-8", StatusCode = code };

    async Task<JObject> BodyAsync()
    {
        using var r = new StreamReader(Request.Body);
        string raw = await r.ReadToEndAsync();
        if (raw.Length > 8192) throw new ArgumentException("too_big");
        return string.IsNullOrWhiteSpace(raw) ? new JObject() : JObject.Parse(raw);
    }

    int EffectiveCap(int queryMaxH = 0)
        => DeviceStore.CombineCap(DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device), queryMaxH);

    [HttpGet, AllowAnonymous, Route("teamplay.js")]
    public ActionResult Plugin()
    {
        Response.Headers["Cache-Control"] = "no-cache";
        bool enabled = TeamPlayRuntime.IsEnabled && ProfilePolicy.SourceEnabled("teamplay");
        string dir = string.IsNullOrEmpty(ModInit.modpath) ? "/opt/lampac/mods/HomeMedia" : ModInit.modpath;
        string body = enabled && System.IO.File.Exists(Path.Combine(dir, "teamplay.js"))
            ? System.IO.File.ReadAllText(Path.Combine(dir, "teamplay.js")).Replace("{localhost}", host)
            : "";
        return Content("window.__home_teamplay_enabled=" + (enabled ? "true" : "false") + ";\n" + body, "application/javascript; charset=utf-8");
    }

    [HttpGet, AllowAnonymous, Route("home/tp/has")]
    public async Task<ActionResult> Has(string keys = "", int max_height = 0)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!TeamPlayRuntime.IsEnabled || !ProfilePolicy.SourceEnabled("teamplay")) return J(new { });
        var parsed = new List<(string media, long tmdb, string key, string title, string orig, int year)>();
        foreach (var raw in (keys ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(80))
        {
            var p = raw.Split(':');
            if (p.Length == 2 && (p[0] == "movie" || p[0] == "tv") && long.TryParse(p[1], out long tid) && tid > 0)
                parsed.Add((p[0], tid, raw, "", "", 0));
        }
        return await HasCore(parsed, max_height);
    }

    [HttpPost, AllowAnonymous, Route("home/tp/has")]
    public async Task<ActionResult> HasPost()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!TeamPlayRuntime.IsEnabled || !ProfilePolicy.SourceEnabled("teamplay")) return J(new { });
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { }); }
        int maxH = (int?)b["max_height"] ?? 0;
        var parsed = new List<(string media, long tmdb, string key, string title, string orig, int year)>();
        foreach (var it in (b["items"] as JArray ?? new JArray()).Children<JObject>().Take(80))
        {
            string m = (string)it["m"] == "tv" ? "tv" : "movie";
            long tid = (long?)it["id"] ?? 0;
            if (tid <= 0) continue;
            parsed.Add((m, tid, $"{m}:{tid}", (string)it["t"] ?? "", (string)it["o"] ?? "", (int?)it["y"] ?? 0));
        }
        return await HasCore(parsed, maxH);
    }

    async Task<ActionResult> HasCore(List<(string media, long tmdb, string key, string title, string orig, int year)> parsed, int max_height)
    {
        int cap = EffectiveCap(max_height);
        var entries = TeamPlayStore.GetBatch(parsed.Select(x => (x.media, x.tmdb)));
        var res = new JObject();
        bool needTv = parsed.Any(x => x.media == "tv");
        var wsets = needTv ? await KpUnified.WatchedSets() : new();
        var resets = needTv ? await KpUnified.RecentResets() : new();
        foreach (var (media, tid, k, title, orig, year) in parsed)
        {
            if (!entries.TryGetValue(k, out var e))
            {
                if (media == "movie" && (title.Length > 0 || orig.Length > 0) && TeamPlayStore.FindRawMovie(title, orig, year) != null)
                {
                    res[k] = new JObject { ["has"] = true, ["new"] = 0 };
                    continue;
                }
                res[k] = new JObject { ["has"] = false, ["new"] = 0 };
                continue;
            }
            if (media == "movie")
            {
                bool has = e.Variants.Count > 0
                    ? TeamPlayStore.HasEligibleVariant(e, cap)
                    : (e.Entitled && (title.Length > 0 || orig.Length > 0) && TeamPlayStore.FindRawMovie(title, orig, year) != null);
                res[k] = new JObject { ["has"] = has, ["new"] = 0 };
            }
            else
            {
                var eps = TeamPlayStore.EpisodeSet(e);
                int unseen = 0;
                if (eps.Count > 0)
                {
                    wsets.TryGetValue(tid, out var ws);
                    resets.TryGetValue(tid, out var rs);
                    var seen = ws != null ? new HashSet<(int, int)>(ws) : new HashSet<(int, int)>();
                    if (rs != null) seen.ExceptWith(rs);
                    unseen = eps.Count(ep => !seen.Contains(ep));
                }
                res[k] = new JObject { ["has"] = e.Entitled, ["new"] = unseen };
            }
        }
        return J(res);
    }

    [HttpGet, AllowAnonymous, Route("home/tp/item")]
    public async Task<ActionResult> Item(string media = "movie", long tmdb = 0, int max_height = 0)
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!TeamPlayRuntime.IsEnabled || !ProfilePolicy.SourceEnabled("teamplay")) return J(new { error = "source_disabled" }, 403);
        if ((media != "movie" && media != "tv") || tmdb <= 0) return J(new { error = "bad_args" }, 400);
        string device = ResolveDevice();
        var slotSt = await TeamPlaySlots.TotalStatusAsync(device);
        if (slotSt.full)
            return J(new { ok = false, error = "tp_slots_busy", message = "слоты воспроизведения заняты", max_slots = slotSt.maxSlots, vod_used = slotSt.vodUsed, tv_used = slotSt.tvUsed }, 409);
        int cap = EffectiveCap(max_height);
        var entry = await TeamPlayScanner.EnsureResolvedAsync(media, tmdb, HttpContext.RequestAborted);
        if (entry == null || !entry.Entitled) return J(new { ok = false, error = "not_found" }, 404);
        if (media == "movie")
        {
            var picked = TeamPlayStore.SelectVariant(entry.Variants, cap);
            if (picked == null)
                return J(new { ok = false, error = "only_4k", max_height = entry.MaxHeight }, 409);
            return J(new
            {
                ok = true, media, tmdb, title = entry.Title, slug = entry.Slug,
                asset_id = picked.AssetId, height = picked.Height, label = picked.Label,
                codec = picked.Codec, duration_sec = picked.DurationSec,
                voices = entry.Voices, variants_count = entry.Variants.Count
            });
        }
        return J(new
        {
            ok = true, media, tmdb, title = entry.Title, slug = entry.Slug,
            seasons = entry.Seasons, voices = entry.Voices
        });
    }

    string ResolveDevice(JObject b = null)
    {
        string d = Profiles.Current?.Device;
        if (!string.IsNullOrWhiteSpace(d)) return d;
        d = (string)b?["device"];
        if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
        d = Request.Query["device"].ToString();
        if (!string.IsNullOrWhiteSpace(d)) return d.Trim();
        return "unknown";
    }

    [HttpPost, AllowAnonymous, Route("home/tp/play")]
    public async Task<ActionResult> Play()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!TeamPlayRuntime.IsEnabled || !ProfilePolicy.SourceEnabled("teamplay")) return J(new { error = "source_disabled" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { error = "bad_json" }, 400); }
        string media = (string)b["media"] == "tv" ? "tv" : "movie";
        long tmdb = (long?)b["tmdb"] ?? 0;
        int season = (int?)b["season"] ?? 0;
        int ep = (int?)b["episode"] ?? 0;
        bool forceTakeover = (bool?)b["force_takeover"] == true;
        if (forceTakeover)
        {
            var curProf = Profiles.Current;
            if (Profiles.Enabled && (curProf == null || curProf.Child))
                forceTakeover = false;
            else if (!Profiles.Enabled && !Guard.Ok(Request))
                forceTakeover = false;
        }
        int cap = EffectiveCap((int?)b["max_height"] ?? 0);
        string device = ResolveDevice(b);

        var slotPre = await TeamPlaySlots.TotalStatusAsync(device);
        if (slotPre.full && !forceTakeover)
            return J(new { ok = false, error = "tp_slots_busy", message = "слоты воспроизведения заняты", max_slots = slotPre.maxSlots, vod_used = slotPre.vodUsed, tv_used = slotPre.tvUsed }, 409);

        var entry = await TeamPlayScanner.EnsureResolvedAsync(media, tmdb, HttpContext.RequestAborted);
        if (entry == null || !entry.Entitled) return J(new { ok = false, error = "not_found" }, 404);

        string assetId = null;
        int height = 0;
        string label = "";
        int durSec = 0;
        if (media == "movie")
        {
            var picked = TeamPlayStore.SelectVariant(entry.Variants, cap);
            if (picked == null) return J(new { ok = false, error = "only_4k" }, 409);
            assetId = picked.AssetId; height = picked.Height; label = picked.Label; durSec = picked.DurationSec;
        }
        else
        {
            var sObj = entry.Seasons.Children<JObject>().FirstOrDefault(x => ((int?)x["season"] ?? (int?)x["s"] ?? 0) == season);
            var epObj = (sObj?["episodes"] as JArray)?.Children<JObject>().FirstOrDefault(x => ((int?)x["episode"] ?? (int?)x["e"] ?? 0) == ep);
            assetId = (string)epObj?["asset_id"];
            durSec = (int?)epObj?["duration_sec"] ?? 0;
            height = cap > 0 && cap < 2160 ? cap : 1080;
            label = height >= 2160 ? "2160p" : height + "p";
            if (string.IsNullOrEmpty(assetId)) return J(new { ok = false, error = "episode_not_found" }, 404);
        }

        var (okLease, lease, busy, tvUsed) = TeamPlaySlots.AcquireWithTv(device, assetId, entry.Title, slotPre.tvUsed, forceTakeover);
        if (!okLease)
            return J(new { ok = false, error = "tp_slots_busy", message = "слоты воспроизведения заняты", max_slots = TeamPlayRuntime.MaxSlots, vod_used = busy.Count, tv_used = tvUsed, active = busy }, 409);

        bool okStream = false;
        int status = 502;
        string streamUrl = null, err = null;
        try
        {
            (okStream, status, streamUrl, err) = await TeamPlayClient.GetStreamUrlAsync(assetId, lease.SlotIndex, HttpContext.RequestAborted);
        }
        catch (Exception ex)
        {
            err = ex.GetType().Name;
            okStream = false;
        }
        if (!okStream)
        {
            TeamPlaySlots.Release(device);
            return J(new { ok = false, error = err ?? "stream_unavailable" }, status == 401 ? 401 : 502);
        }
        if (entry.Voices.Length == 0)
        {
            _ = Task.Run(async () =>
            {
                var vs = await TeamPlayClient.ProbeHlsVoicesAsync(streamUrl);
                if (vs.Count > 0) TeamPlayStore.UpdateVoices(media, tmdb, vs);
            });
        }
        return J(new { ok = true, url = streamUrl, asset_id = assetId, height, label, duration_sec = durSec, title = entry.Title, slot = lease.SlotIndex });
    }

    [HttpPost, AllowAnonymous, Route("home/tp/heartbeat")]
    public async Task<ActionResult> Heartbeat()
    {
        Response.Headers["Cache-Control"] = "no-store";
        JObject b = null;
        try { b = await BodyAsync(); } catch { }
        string device = ResolveDevice(b);
        return J(new { ok = TeamPlaySlots.Heartbeat(device) });
    }

    [HttpPost, AllowAnonymous, Route("home/tp/stop")]
    public async Task<ActionResult> Stop()
    {
        Response.Headers["Cache-Control"] = "no-store";
        JObject b = null;
        try { b = await BodyAsync(); } catch { }
        string device = ResolveDevice(b);
        TeamPlaySlots.Release(device);
        return J(new { ok = true });
    }

    async Task<object> AdminStatusAsync()
    {
        var tot = await TeamPlaySlots.TotalStatusAsync(null);
        return new
        {
            enabled = TeamPlayRuntime.IsEnabled,
            max_slots = TeamPlayRuntime.MaxSlots,
            slots_used = tot.used,
            vod_used = tot.vodUsed,
            tv_used = tot.tvUsed,
            tv_clients = tot.tvClients,
            auth = TeamPlayStore.AuthPublicStatus(),
            catalog = TeamPlayStore.Stats(),
            scanner = TeamPlayScanner.Status(),
            active_slots = TeamPlaySlots.Snapshot(),
            devices = DeviceStore.List().Children<JObject>().Select(d => new
            {
                id = (string)d["id"],
                name = (string)d["name"],
                max_height = DeviceStore.EffectiveMaxHeight((string)d["id"])
            }).ToArray()
        };
    }

    [HttpGet, AllowAnonymous, Route("home/admin/teamplay")]
    public async Task<ActionResult> AdminGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        return J(await AdminStatusAsync());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay")]
    public async Task<ActionResult> AdminSet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { error = "bad_json" }, 400); }
        if (b["enabled"] != null && b["enabled"].Type == JTokenType.Boolean)
        {
            TeamPlayRuntime.SetEnabled((bool)b["enabled"]);
            AltsController.ClearPartsByPrefix("tp:");
            KinoPubCardsController.InvalidateStripsDebounced();
        }
        if (b["max_slots"] != null && int.TryParse(b["max_slots"].ToString(), out int ms))
            TeamPlayRuntime.SetMaxSlots(ms);
        return J(await AdminStatusAsync());
    }

    [HttpGet, AllowAnonymous, Route("home/tp/pair/status")]
    public async Task<ActionResult> PairStatus()
    {
        Response.Headers["Cache-Control"] = "no-store";
        var auth = (JObject)JObject.FromObject(TeamPlayStore.AuthPublicStatus());
        var slotSt = await TeamPlaySlots.TotalStatusAsync(Profiles.Current?.Device);
        return J(new
        {
            enabled = TeamPlayRuntime.IsEnabled,
            paired = (bool?)auth["paired"] == true,
            account = (string)auth["account"] ?? "",
            slots_used = slotSt.used,
            max_slots = slotSt.maxSlots
        });
    }

    [HttpPost, AllowAnonymous, Route("home/tp/pair")]
    public async Task<ActionResult> PairFromApp()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.Ok(Request)) return J(new { ok = false, error = "forbidden" }, 403);
        var cur = Profiles.Current;
        if (Profiles.Enabled && (cur == null || cur.Child))
            return J(new { ok = false, error = "profile_forbidden" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { ok = false, error = "bad_json" }, 400); }
        string code = ((string)b["code"] ?? "").Trim();
        if (!Regex.IsMatch(code, @"^\d{6}$")) return J(new { ok = false, error = "bad_code" }, 400);
        var (ok, session, err) = await TeamPlayClient.ExchangeCodeAsync(code, "TeamPlay Web", HttpContext.RequestAborted);
        if (!ok) return J(new { ok = false, error = err ?? "pair_failed" }, 502);
        _ = Task.Run(() => TeamPlayScanner.RunIfDueAsync(force: true));
        return J(new { ok = true, account = session?.UserLogin ?? "" });
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay/pair")]
    public async Task<ActionResult> AdminPair()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { error = "bad_json" }, 400); }
        string code = ((string)b["code"] ?? "").Trim();
        if (!Regex.IsMatch(code, @"^\d{6}$")) return J(new { ok = false, error = "bad_code" }, 400);
        var (ok, _, err) = await TeamPlayClient.ExchangeCodeAsync(code, "TeamPlay Web", HttpContext.RequestAborted);
        if (!ok) return J(new { ok = false, error = err ?? "pair_failed" }, 502);
        _ = Task.Run(() => TeamPlayScanner.RunIfDueAsync(force: true));
        return J(new { ok = true, status = await AdminStatusAsync() });
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay/logout")]
    public async Task<ActionResult> AdminLogout()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        await TeamPlayClient.LogoutAsync(HttpContext.RequestAborted);
        return J(await AdminStatusAsync());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay/scan")]
    public async Task<ActionResult> AdminScan()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        _ = System.Threading.Tasks.Task.Run(() => TeamPlayScanner.RunIfDueAsync(force: true));
        return J(await AdminStatusAsync());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay/slots/release")]
    public async Task<ActionResult> AdminReleaseSlots()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { b = new JObject(); }
        string dev = (string)b["device"];
        if (string.IsNullOrEmpty(dev)) TeamPlaySlots.ReleaseAll();
        else TeamPlaySlots.Release(dev);
        return J(await AdminStatusAsync());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/teamplay/device")]
    public async Task<ActionResult> AdminDeviceQuality()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        JObject b;
        try { b = await BodyAsync(); } catch { return J(new { error = "bad_json" }, 400); }
        string dev = (string)b["device"];
        int mh = (int?)b["max_height"] ?? 0;
        if (!DeviceStore.ValidId(dev)) return J(new { error = "bad_device" }, 400);
        DeviceStore.SetQualitySync(dev, mh);
        return J(await AdminStatusAsync());
    }
}
