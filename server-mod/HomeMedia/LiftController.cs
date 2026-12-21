using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace HomeMedia;

public static class LiftRuntime
{
    public static string Agent => Environment.GetEnvironmentVariable("LIFT_USER_AGENT")
        ?? "Mozilla/5.0 (Linux; Android 11; Android TV; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/130.0.6723.107 Safari/537.36";

    static LiftApiClient CreateClient()
    {
        try
        {
            return new LiftApiClient(
                (Environment.GetEnvironmentVariable("LIFT_API_ROOTS") ?? "https://api.faphz.com/,https://api.twemd.ws/")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => new Uri(x.Trim())),
                (Environment.GetEnvironmentVariable("LIFT_CDN_HOSTS") ?? "")
                    .Split(',', StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()),
                Environment.GetEnvironmentVariable("LIFT_API_BASIC_B64"),
                Agent);
        }
        catch (Exception e) when (e is ArgumentException || e is FormatException)
        {
            throw new InvalidOperationException("lift_not_configured");
        }
    }

    static readonly Lazy<LiftApiClient> client = new(CreateClient);
    public static bool IsConfigured => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LIFT_API_BASIC_B64"));
    public static LiftApiClient Client => client.Value;
    public static LiftService Service => new(Client, Agent);
}

// Middleware keeps the existing Home scope/session boundary.
public class LiftController : BaseController
{
    static ContentResult J(object value, int code = 200)
        => new() { Content = JsonConvert.SerializeObject(value), ContentType = "application/json; charset=utf-8", StatusCode = code };

    static void Admin()
    {
        if (Profiles.Current == null) throw new UnauthorizedAccessException("session_required");
        if (!Profiles.Current.Admin || Profiles.Current.Child) throw new UnauthorizedAccessException("admin_required");
    }

    static long N(JObject b, string key, long fallback = 0)
        => b[key] == null ? fallback : long.TryParse(b[key].ToString(), out long n) ? n : throw new ArgumentException("bad_" + key);

    static LiftTarget Target(JObject b)
        => LiftTarget.Parse((string)b["media"], N(b, "tmdb"), checked((int)N(b, "season")), checked((int)N(b, "episode")), N(b, "item"));

    static LiftTarget TargetTmdb(JObject b)
        => LiftTarget.Parse((string)b["media"], N(b, "tmdb"), checked((int)N(b, "season")), checked((int)N(b, "episode")));

    async Task<JObject> Body()
    {
        using var r = new StreamReader(Request.Body);
        char[] buf = new char[4097];
        int n = 0;
        while (n < buf.Length)
        {
            int k = await r.ReadAsync(buf.AsMemory(n), HttpContext.RequestAborted);
            if (k == 0) break;
            n += k;
        }
        if (n > 4096) throw new ArgumentException("payload_too_large");
        try { return JObject.Parse(new string(buf, 0, n)); }
        catch (JsonException) { throw new ArgumentException("bad_json"); }
    }

    async Task<ActionResult> Run(Func<Task<object>> action)
    {
        Response.Headers["Cache-Control"] = "no-store";
        try { return J(await action()); }
        catch (UnauthorizedAccessException e) { return J(new { error = e.Message }, e.Message == "session_required" ? 401 : 403); }
        catch (ArgumentException) { return J(new { error = "bad_request" }, 400); }
        catch (OverflowException) { return J(new { error = "bad_request" }, 400); }
        catch (JsonException) { return J(new { error = "lift_invalid_json" }, 502); }
        catch (System.Xml.XmlException) { return J(new { error = "lift_invalid_mpd" }, 502); }
        catch (InvalidOperationException e) { return J(new { error = e.Message }, e.Message == "lift_not_configured" ? 503 : e.Message == "source_disabled" ? 403 : 409); }
        catch (InvalidDataException e) { Console.WriteLine($"[lift] {e.Message}"); return J(new { error = e.Message }, e.Message.Contains("voice") || e.Message.Contains("unavailable") ? 409 : 502); }
        catch (OperationCanceledException) { Console.WriteLine("[lift] timeout"); return J(new { error = "lift_timeout" }, 504); }
        catch (HttpRequestException ex) { Console.WriteLine($"[lift] upstream: {ex.Message} / {ex.InnerException?.Message}"); return J(new { error = "lift_upstream_unavailable" }, 502); }
    }

    [HttpGet, AllowAnonymous, Route("lift.js")]
    public ActionResult Plugin()
    {
        string dir = string.IsNullOrEmpty(ModInit.modpath) ? "/opt/lampac/mods/HomeMedia" : ModInit.modpath;
        bool enabled = Profiles.Current != null && HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabled("lift");
        string text = "window.__home_lift_enabled=" + (enabled ? "true" : "false") + ";\n"
            + System.IO.File.ReadAllText(Path.Combine(dir, "lift-flow.js")) + "\n"
            + System.IO.File.ReadAllText(Path.Combine(dir, "lift.js")).Replace("{localhost}", host) + "\n"
            + System.IO.File.ReadAllText(Path.Combine(dir, "LiftBeforeNative.js"));
        return Content(text, "application/javascript; charset=utf-8");
    }

    [HttpPost, AllowAnonymous, Route("home/lift/find")]
    public Task<ActionResult> Find() => Run(async () =>
    {
        Admin();
        var b = await Body();
        string q = (string)b["query"];
        var raw = await LiftRuntime.Client.Search(q, HttpContext.RequestAborted);
        if (raw["items"] is not JArray items) throw new InvalidDataException("lift_search_schema_changed");
        return new { items };
    });

    [HttpPost, AllowAnonymous, Route("home/lift/bind")]
    public Task<ActionResult> Bind() => Run(async () =>
    {
        Admin();
        var b = await Body();
        var t = TargetTmdb(b);
        await LiftService.Require(t);
        long item = N(b, "item");
        int season = checked((int)N(b, "provider_season"));
        int episode = checked((int)N(b, "provider_episode"));
        if (t.Media == "tv")
        {
            var meta = await KpMap.TmdbRaw($"tv/{t.Tmdb}/season/{t.Season}?language=ru-RU");
            if (!(meta?["episodes"] as JArray ?? new JArray()).Any(x => (int?)x["episode_number"] == t.Episode))
                throw new InvalidDataException("lift_tmdb_episode_missing");
        }
        var p = await LiftRuntime.Client.Playlist(item, HttpContext.RequestAborted);
        LiftPlaylistCache.Put(item, p);
        var e = LiftPlaylist.Select(p, t.Media == "movie", season, episode);
        var domains = LiftApiClient.ExtractVideoDomains(p);
        var descriptor = await LiftStreamPolicy.DescribeAsync(LiftRuntime.Client, e, domains, 0, null, HttpContext.RequestAborted);
        if (((JArray)descriptor["voices"]).Count == 0) throw new InvalidDataException("lift_audio_mapping_unverified");
        var binding = LiftBindings.Put(t, item, t.Media == "movie", season, episode);
        return new { binding };
    });

    [HttpPost, AllowAnonymous, Route("home/lift/bind-title")]
    public Task<ActionResult> BindTitle() => Run(async () =>
    {
        Admin();
        var b = await Body();
        string media = (string)b["media"];
        long tmdb = N(b, "tmdb");
        long item = N(b, "item");
        if (media is not ("movie" or "tv") || tmdb <= 0 || item <= 0)
            throw new ArgumentException("bad_request");
        var sample = LiftTarget.Parse(media, tmdb, media == "tv" ? 1 : 0, media == "tv" ? 1 : 0);
        await LiftService.Require(sample);

        var pl = await LiftRuntime.Client.Playlist(item, HttpContext.RequestAborted);
        bool validKind = media == "movie"
            ? pl["streams"] is JObject
            : (pl["seasons"] as JArray)?.Count > 0;
        if (!validKind) throw new InvalidDataException("lift_wrong_media_type");
        LiftPlaylistCache.Put(item, pl);

        var mapping = new JObject
        {
            ["status"] = "matched",
            ["mode"] = "manual",
            ["item"] = item,
            ["movie"] = media == "movie",
            ["name"] = (string)pl["title"] ?? "",
            ["matched_at"] = HomeDb.Now(),
            ["expires_at"] = null,
            ["approved_by"] = Profiles.CurrentId,
            ["revision"] = Guid.NewGuid().ToString("N"),
            ["edition"] = Guid.NewGuid().ToString("N")
        };
        var binding = LiftBindings.PutTitle(media, tmdb, mapping);
        AltsController.InvalidateLift(media, tmdb);
        return new { ok = true, binding };
    });

    [HttpPost, AllowAnonymous, Route("home/lift/episodes")]
    public Task<ActionResult> Episodes() => Run(async () =>
    {
        Admin();
        var b = await Body();
        var t = TargetTmdb(b);
        await LiftService.Require(t);
        var card = await KpMap.TmdbCard("tv", t.Tmdb);
        return new
        {
            seasons = (card?["seasons"] as JArray ?? new JArray()).Children<JObject>()
                .Where(s => (int?)s["season_number"] >= 0 && (int?)s["episode_count"] > 0)
                .Select(s => new JObject { ["season"] = s["season_number"], ["count"] = s["episode_count"], ["title"] = s["name"] })
        };
    });

    [HttpPost, AllowAnonymous, Route("home/lift/catalog")]
    public Task<ActionResult> Catalog() => Run(async () =>
    {
        Admin();
        var b = await Body();
        var t = TargetTmdb(b);
        await LiftService.Require(t);
        var p = await LiftRuntime.Client.Playlist(N(b, "item"), HttpContext.RequestAborted);
        LiftPlaylistCache.Put(N(b, "item"), p);
        if (t.Media == "movie")
        {
            if (p["streams"] is not JObject) throw new InvalidDataException("lift_not_a_movie");
            return new { items = new JArray(new JObject { ["season"] = 0, ["episode"] = 0, ["title"] = (string)p["title"] ?? "Фильм" }) };
        }
        var rows = new JArray();
        foreach (var season in (p["seasons"] as JArray ?? new JArray()).Children<JObject>())
            foreach (var e in (season["episodes"] as JArray ?? new JArray()).Children<JObject>())
            {
                if (!int.TryParse(season["season"]?.ToString(), out int s) || !int.TryParse(e["episode"]?.ToString(), out int ep) || s < 0 || ep < 1) continue;
                rows.Add(new JObject { ["season"] = s, ["episode"] = ep, ["title"] = (string)e["title"] ?? ("Сезон " + s + " · серия " + ep) });
            }
        return new { items = rows };
    });

    [HttpPost, AllowAnonymous, Route("home/lift/options")]
    public Task<ActionResult> Options() => Run(async () =>
    {
        var b = await Body();
        int maxH = DeviceStore.CombineCap(DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device), checked((int)N(b, "max_height", 0)));
        bool vp9Hw = b["vp9_hw"]?.Type == JTokenType.Boolean ? (bool)b["vp9_hw"] : true;
        return await LiftRuntime.Service.Resolve(Target(b), (string)b["voice_name"], null, maxH, vp9Hw, HttpContext.RequestAborted);
    });

    [HttpPost, AllowAnonymous, Route("home/lift/resolve")]
    public Task<ActionResult> Resolve() => Run(async () =>
    {
        var b = await Body();
        string voice = (string)b["voice_name"];
        string revision = (string)b["binding_revision"];
        int maxH = DeviceStore.CombineCap(DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device), checked((int)N(b, "max_height", 0)));
        bool vp9Hw = b["vp9_hw"]?.Type == JTokenType.Boolean ? (bool)b["vp9_hw"] : true;
        return await LiftRuntime.Service.Resolve(Target(b), string.IsNullOrWhiteSpace(voice) ? null : voice,
            string.IsNullOrWhiteSpace(revision) ? null : revision, maxH, vp9Hw, HttpContext.RequestAborted);
    });

    [HttpPost, AllowAnonymous, Route("home/lift/position-context")]
    public Task<ActionResult> PositionContext() => Run(async () =>
    {
        var b = await Body();
        var t = Target(b);
        await LiftService.Require(t);
        return LiftService.PositionContext(t, (string)b["binding_revision"]);
    });

    [HttpGet, AllowAnonymous, Route("home/lift/item")]
    public Task<ActionResult> Item(string media, long tmdb = 0, long item = 0) => Run(async () =>
    {
        var sample = LiftTarget.Parse(media, tmdb, media == "tv" ? 1 : 0, media == "tv" ? 1 : 0, item);
        await LiftService.Require(sample);
        var saved = LastPlayStore.GetForRead(sample.Card);
        string lastVoice = (string)saved?["voice_name"];

        JObject titleBinding = null;
        long itemId = item;
        bool matched = itemId > 0;
        if (!sample.IsDirect)
        {
            titleBinding = await LiftMatcher.EnsureMatchedAsync(LiftRuntime.Client, media, tmdb, HttpContext.RequestAborted);
            matched = (string)titleBinding?["status"] == "matched" && ((long?)titleBinding["item"] ?? 0) > 0;
            itemId = matched ? (long)titleBinding["item"] : 0;
        }

        if (!matched)
        {
            return new
            {
                matched = false,
                item = 0,
                candidates = titleBinding?["candidates"] ?? new JArray(),
                seasons = new JArray(),
                last_voice = lastVoice
            };
        }
        int minH = TorrentQuality.MinQualityHeight();
        var itemMeta = LiftPlaylistCache.Get(itemId, allowStale: true);
        int itemMaxH = (int?)itemMeta?["max_quality_height"] ?? 0;
        if (minH > 0 && itemMaxH > 0 && itemMaxH < minH)
        {
            return new
            {
                matched = false,
                item = itemId,
                reason = "no_stream_matching_quality",
                candidates = titleBinding?["candidates"] ?? new JArray(),
                seasons = new JArray(),
                last_voice = lastVoice
            };
        }
        var seasonsOut = new JArray();
        if (media == "tv")
        {
            var meta = await LiftPlaylistCache.GetOrFetchAsync(LiftRuntime.Client, itemId, HttpContext.RequestAborted);
            HashSet<(int, int)> seen = new();
            if (!sample.IsDirect)
            {
                var wsets = await KpUnified.WatchedSets();
                wsets.TryGetValue(tmdb, out var seenSet);
                var resets = await KpUnified.RecentResets();
                resets.TryGetValue(tmdb, out var resetSet);
                if (seenSet != null) seen.UnionWith(seenSet);
                if (resetSet != null) seen.ExceptWith(resetSet);
            }

            string tlPrefix = sample.IsDirect ? $"tv-lf{itemId}-s%" : $"tv-{tmdb}-s%";
            var tlRows = new Dictionary<string, (double time, double percent)>(StringComparer.OrdinalIgnoreCase);
            HomeDb.With(c =>
            {
                foreach (var row in HomeDb.Query(c,
                    "SELECT id, t, p FROM timeline WHERE profile_id=@profile AND id LIKE @p",
                    ("@p", tlPrefix)))
                {
                    string tid = Convert.ToString(row[0]) ?? "";
                    double tt = row[1] == null || row[1] == DBNull.Value ? 0 : Convert.ToDouble(row[1]);
                    double tp = row[2] == null || row[2] == DBNull.Value ? 0 : Convert.ToDouble(row[2]);
                    if (!string.IsNullOrEmpty(tid)) tlRows[tid] = (tt, tp);
                }
                return 0;
            });

            foreach (var s in (meta?["seasons"] as JArray ?? new JArray()).Children<JObject>())
            {
                int sn = (int?)s["season"] ?? 0;
                var epsOut = new JArray();
                int watchedCount = 0;
                foreach (var e in (s["episodes"] as JArray ?? new JArray()).Children<JObject>())
                {
                    int en = (int?)e["episode"] ?? 0;
                    if (en < 1) continue;
                    string id = sample.IsDirect ? $"tv-lf{itemId}-s{sn}e{en}" : $"tv-{tmdb}-s{sn}e{en}";
                    bool watched = seen.Contains((sn, en));
                    tlRows.TryGetValue(id, out var tl);
                    if (!watched && tl.percent >= 85) watched = true;
                    if (watched) watchedCount++;
                    var epObj = new JObject
                    {
                        ["season"] = sn,
                        ["episode"] = en,
                        ["title"] = (string)e["title"] ?? $"Серия {en}",
                        ["watched"] = watched,
                        ["time"] = tl.time,
                        ["percent"] = tl.percent,
                        ["hash"] = LiftBindings.ProgressHash(LiftTarget.Parse("tv", sample.IsDirect ? 0 : tmdb, sn, en, sample.IsDirect ? itemId : 0))
                    };
                    epsOut.Add(epObj);
                }
                if (epsOut.Count > 0)
                {
                    seasonsOut.Add(new JObject
                    {
                        ["season"] = sn,
                        ["title"] = sn == 0 ? "Спецвыпуски" : $"Сезон {sn}",
                        ["watched_count"] = watchedCount,
                        ["total_count"] = epsOut.Count,
                        ["episodes"] = epsOut
                    });
                }
            }
        }

        return new
        {
            matched = true,
            item = itemId,
            mode = sample.IsDirect ? "direct" : ((string)titleBinding?["mode"] ?? "auto"),
            name = (string)titleBinding?["name"] ?? "",
            candidates = titleBinding?["candidates"] ?? new JArray(),
            seasons = seasonsOut,
            last_voice = lastVoice,
            resume = saved,
            in_my = sample.IsDirect && ProfileLibrary.HasLift(sample.Media, itemId)
        };
    });

    [HttpGet, AllowAnonymous, Route("home/lift/has")]
    public Task<ActionResult> Has(string keys) => Run(async () =>
    {
        if (Profiles.Current == null) throw new UnauthorizedAccessException("session_required");
        if (HomeDb.Get("module_lift") != "1" || !ProfilePolicy.SourceEnabled("lift"))
            return (object)new Dictionary<string, object>();

        var list = (keys ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.Contains(':')).Take(50).ToList();
        var bindings = LiftBindings.GetTitleBatch(list);
        var wsets = await KpUnified.WatchedSets();
        var resets = await KpUnified.RecentResets();
        var result = new Dictionary<string, object>(StringComparer.Ordinal);

        foreach (var k in list)
        {
            if (!bindings.TryGetValue(k, out var b))
            {
                result[k] = null;
                var sep = k.IndexOf(':');
                if (sep > 0 && long.TryParse(k[(sep + 1)..], out long tid0) && tid0 > 0)
                {
                    string m0 = k[..sep];
                    if (m0 is "movie" or "tv") LiftMatcher.TryScheduleMatch(LiftRuntime.Client, m0, tid0);
                }
                continue;
            }
            if ((string)b["status"] != "matched" || ((long?)b["item"] ?? 0) <= 0)
            {
                result[k] = new { has = false, @new = 0 };
                continue;
            }
            long lfItem = (long)b["item"];
            if (LiftPlaylistCache.Get(lfItem, allowStale: false) == null)
                LiftPlaylistCache.TryScheduleRefresh(LiftRuntime.Client, lfItem);
            if (k.StartsWith("tv:", StringComparison.Ordinal) && long.TryParse(k[3..], out long tid))
            {
                var eps = LiftPlaylistCache.EpisodeSet(lfItem);
                int unseen = 0;
                if (eps.Count > 0)
                {
                    wsets.TryGetValue(tid, out var ws);
                    resets.TryGetValue(tid, out var rs);
                    var seen = ws != null ? new HashSet<(int, int)>(ws) : new HashSet<(int, int)>();
                    if (rs != null) seen.ExceptWith(rs);
                    unseen = eps.Count(e => !seen.Contains(e));
                }
                result[k] = new { has = true, @new = unseen };
            }
            else
            {
                result[k] = new { has = true, @new = 0 };
            }
        }
        return result;
    });

    static object LiftAdminStatus()
    {
        JObject novelty = null;
        try
        {
            string raw = HomeDb.Get("lift_novelty_status_v1");
            if (!string.IsNullOrEmpty(raw)) novelty = JObject.Parse(raw);
        }
        catch { }
        int liftOnlyCount = 0, matchedRefsCount = 0;
        try { liftOnlyCount = LiftOnlyStore.List().Count; } catch { }
        try { matchedRefsCount = LiftBindings.GetMatchedItemIds().Count; } catch { }
        var profilesEnabled = new List<string>();
        try
        {
            foreach (var p in Profiles.List().Children<JObject>())
                if ((bool?)p["settings"]?["sources"]?["lift"] == true && (string)p["id"] is string pid && pid.Length > 0)
                    profilesEnabled.Add(pid);
        }
        catch { }
        return new
        {
            configured = LiftRuntime.IsConfigured,
            enabled = HomeDb.Get("module_lift") == "1",
            novelty,
            lift_only_count = liftOnlyCount,
            matched_refs_count = matchedRefsCount,
            profiles_enabled = profilesEnabled
        };
    }

    [HttpGet, AllowAnonymous, Route("home/admin/lift")]
    public ActionResult AdminLiftGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        return J(LiftAdminStatus());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/lift")]
    public async Task<ActionResult> AdminLiftSet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return J(new { error = "admin_required" }, 403);
        JObject b;
        try { b = await Body(); }
        catch { return J(new { error = "bad_json" }, 400); }
        if (b["enabled"] == null || b["enabled"].Type != JTokenType.Boolean)
            return J(new { error = "bad_enabled" }, 400);
        HomeDb.Set("module_lift", (bool)b["enabled"] ? "1" : "0");
        AltsController.ClearPartsByPrefix("lf:");
        KinoPubCardsController.InvalidateStripsDebounced();
        return J(LiftAdminStatus());
    }
}
