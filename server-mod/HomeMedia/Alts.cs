using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;

namespace HomeMedia;

// Варианты для «Продолжить» и озвучки для карточки: где ещё есть нужная серия (или фильм) и в каком качестве — Кинопаб (с озвучками), аниме-источники
// (AniLibria, AnimeLib, Kodik, с озвучками) и торренты (лучшее качество среди раздач, озвучки из раздач). Данные собираются тремя независимыми
// частями параллельно; каждая часть кэшируется: свежая (30 минут) отдаётся сразу, устаревшая (до 12 часов) отдаётся сразу и обновляется в фоне.
public class AltsController : BaseController
{
    static ActionResult Json(object o, int code = 200) => new ContentResult
    {
        Content = o is string s ? s : JsonConvert.SerializeObject(o),
        ContentType = "application/json; charset=utf-8",
        StatusCode = code
    };

    // 3 — 4K, 2 — FHD, 1 — HD, 0 — SD
    static int QT(string q)
    {
        q = (q ?? "").ToLowerInvariant();
        return q.Contains("2160") || q.Contains("4k") ? 3 : q.Contains("1080") ? 2 : q.Contains("720") ? 1 : 0;
    }

    static int FilesTier(JToken files)
        => (files as JArray)?.Children<JObject>().Select(f => QT((string)f["quality"])).DefaultIfEmpty(-1).Max() ?? -1;

    static List<string> Voices(JToken v)
        => ((v?["audios"] as JArray) ?? new JArray()).Children<JObject>()
            .Select(a => (string)(a["author"] is JObject au ? au["title"] : null) ?? (string)(a["type"] is JObject ty ? ty["title"] : null))
            .Where(x => !string.IsNullOrEmpty(x) && !AnimeCatalog.BadVoice(x)).Distinct().Take(6).ToList();

    // ------------------------------------------------------------------ кэш частей (свежее / устаревшее + фоновое обновление)
    const long Fresh = 30 * 60_000, Stale = 12L * 3600_000;
    static readonly ConcurrentDictionary<string, (long at, Task<JObject> task)> parts = new();
    static readonly ConcurrentDictionary<string, byte> refreshing = new();
    static readonly ConcurrentDictionary<long, long> animeWarmCooldown = new();
    static readonly System.Threading.SemaphoreSlim animeBgGate = new(2, 2);

    static readonly ConcurrentDictionary<string, long> liftNegUntil = new();
    public static void InvalidateAnime(string media, long tmdb) => parts.TryRemove($"an:{media}:{tmdb}", out _);
    public static void InvalidateLift(string media, long tmdb) { parts.TryRemove($"lf:{media}:{tmdb}", out _); liftNegUntil.TryRemove($"lf:{media}:{tmdb}", out _); }

    public static HashSet<(int s, int e)> AnimeEpisodesCached(long tmdb)
    {
        if (tmdb <= 0) return null;
        string key = $"an:tv:{tmdb}";
        long now = HomeDb.Now();
        if (parts.TryGetValue(key, out var e) && e.task.IsCompletedSuccessfully)
        {
            var res = e.task.Result;
            long age = now - e.at;
            if (res?["_err"] == null && age < Stale)
            {
                if (age >= Fresh) TryScheduleAnimeWarm(tmdb);
                return ExtractAnimeEpisodes(res);
            }
        }
        var dbHit = AnimeCatalog.Cached($"tv:{tmdb}", allowStale: true, out bool stale);
        if (dbHit != null)
        {
            var payload = BuildAnimePayload("tv", dbHit);
            parts[key] = (stale ? now - Fresh : now, Task.FromResult(payload));
            if (stale) TryScheduleAnimeWarm(tmdb);
            return ExtractAnimeEpisodes(payload);
        }
        TryScheduleAnimeWarm(tmdb);
        return null;
    }

    static HashSet<(int s, int e)> ExtractAnimeEpisodes(JObject res)
    {
        var set = new HashSet<(int s, int e)>();
        if (res?["anime"] is JArray arr)
        {
            foreach (var a in arr.Children<JObject>())
            {
                int sn = (int?)a["season"] ?? 0;
                if (sn <= 0 || a["eps"] is not JArray eps) continue;
                foreach (var n in eps) { int en = (int?)n ?? 0; if (en > 0) set.Add((sn, en)); }
            }
        }
        return set;
    }

    static void TryScheduleAnimeWarm(long tmdb)
    {
        long now = HomeDb.Now();
        if (animeWarmCooldown.TryGetValue(tmdb, out long last) && now - last < 300_000) return;
        string key = $"an:tv:{tmdb}";
        if (!animeBgGate.Wait(0)) return;
        if (!refreshing.TryAdd(key, 0)) { animeBgGate.Release(); return; }
        animeWarmCooldown[tmdb] = now;
        if (animeWarmCooldown.Count > 512)
            foreach (var kv in animeWarmCooldown.ToArray())
                if (now - kv.Value >= 300_000) animeWarmCooldown.TryRemove(kv.Key, out _);
        _ = Task.Run(async () =>
        {
            try
            {
                var r = await Safe(() => FetchAnime("tv", tmdb));
                if (r["_err"] == null) parts[key] = (HomeDb.Now(), Task.FromResult(r));
            }
            finally { refreshing.TryRemove(key, out _); animeBgGate.Release(); }
        });
    }

    static async Task<JObject> Safe(Func<Task<JObject>> make)
    {
        try { return await make(); } catch { return new JObject { ["_err"] = true }; }
    }

    static Task<JObject> Part(string key, Func<Task<JObject>> make)
    {
        long now = HomeDb.Now();
        if (parts.TryGetValue(key, out var e))
        {
            long age = now - e.at;
            bool err = e.task.IsCompletedSuccessfully && e.task.Result["_err"] != null;
            if (age < (err ? 60_000 : Fresh)) return e.task;
            if (!err && age < Stale && e.task.IsCompletedSuccessfully)
            {
                if (refreshing.TryAdd(key, 0))
                    _ = Task.Run(async () =>
                    {
                        try { var r = await Safe(make); if (r["_err"] == null) parts[key] = (HomeDb.Now(), Task.FromResult(r)); }
                        finally { refreshing.TryRemove(key, out _); }
                    });
                return e.task;
            }
        }
        var t = Safe(make);
        parts[key] = (now, t);
        return t;
    }

    public static void InvalidateKp()
    {
        foreach (var k in parts.Keys)
            if (k.StartsWith("kp:")) parts.TryRemove(k, out _);
    }

    // фоновый прогрев при открытии карточки
    public static void Prefetch(string media, long tmdb, string prof = null)
    {
        string who = prof ?? KpStore.DefaultProfile;
        Availability.Open(media, tmdb, who);
        _ = Collect(media, tmdb, who);
    }

    // ------------------------------------------------------------------ части
    static Task<JObject> PartKp(string media, long tmdb, string prof) => Part($"kp:{prof}:{media}:{tmdb}", async () =>
    {
        var o = new JObject { ["kinopub_eps"] = new JArray() };
        if (KpBrowser.CaptureEnabled)
        {
            long capKp = KpMap.CachedKp(media, tmdb);
            if (capKp <= 0) return new JObject { ["kinopub_eps"] = new JArray(), ["_err"] = true };
            var capItem = KpItemStore.Get(capKp);
            if (capItem == null) return new JObject { ["kinopub_eps"] = new JArray(), ["_err"] = true };
            o["kp"] = capKp;
            int maxH = (int?)capItem["max_height"] ?? 0;
            int tier = maxH >= 2160 ? 3 : maxH >= 1080 ? 2 : maxH >= 720 ? 1 : maxH >= 480 ? 0 : -1;
            var capVoices = (capItem["voices"] as JArray)?.Children<JObject>()
                .Select(v => ((string)v["name"])?.Trim())
                .Where(n => !string.IsNullOrEmpty(n) && !AnimeCatalog.BadVoice(n))
                .Distinct().Take(14).ToList() ?? new List<string>();
            var capArr = (JArray)o["kinopub_eps"];
            if (capItem["seasons"] is JArray capSeasons && capSeasons.Count > 0)
            {
                foreach (var s in capSeasons.Children<JObject>())
                {
                    int sNum = (int?)s["number"] ?? 1;
                    var eps = s["episodes"] as JArray;
                    if (eps != null && eps.Count > 0)
                    {
                        foreach (var e in eps.Children<JObject>())
                            capArr.Add(new JObject { ["s"] = sNum, ["e"] = (int?)e["number"] ?? 1, ["tier"] = tier, ["voices"] = new JArray(capVoices) });
                    }
                    else if (tier >= 0 || capVoices.Count > 0)
                    {
                        capArr.Add(new JObject { ["s"] = sNum, ["e"] = 1, ["tier"] = tier, ["voices"] = new JArray(capVoices) });
                    }
                }
            }
            else if (tier >= 0 || capVoices.Count > 0)
            {
                capArr.Add(new JObject { ["s"] = 0, ["e"] = 1, ["tier"] = tier, ["voices"] = new JArray(capVoices) });
            }
            return o;
        }
        string tok = await KpStore.Token(prof);
        if (tok == null) return o;
        long kp = KpMap.CachedKp(media, tmdb);
        if (kp == 0 && !KpMap.IsKnown(media, tmdb)) kp = await KpMap.LookupKp(media, tmdb, prof);
        if (kp <= 0) return o;
        var item = KpItemStore.Get(kp);
        if (item == null || await KpItemStore.BehindTmdb(item, kp))
        {
            var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/items/{kp}", tok, null, prof);
            if (code != 200) return new JObject { ["_err"] = true };
            KpItemStore.Remember(body);
            await KpItemStore.MarkAsked(kp);
            item = JObject.Parse(body)["item"] as JObject;
        }
        o["kp"] = kp;
        var arr = (JArray)o["kinopub_eps"];
        if (item?["seasons"] is JArray seasons && seasons.Count > 0)
        {
            foreach (var s in seasons.Children<JObject>())
                foreach (var e in ((JArray)s["episodes"]).Children<JObject>())
                    arr.Add(new JObject { ["s"] = (int)s["number"], ["e"] = (int)e["number"], ["tier"] = FilesTier(e["files"]), ["voices"] = new JArray(Voices(e)) });
        }
        else if (item?["videos"] is JArray vids && vids.Count > 0)
        {
            var v = vids[0];
            arr.Add(new JObject { ["s"] = 0, ["e"] = 1, ["tier"] = FilesTier(v["files"]), ["voices"] = new JArray(Voices(v)) });
        }
        return o;
    });

    static Task<JObject> PartAnime(string media, long tmdb) => Part($"an:{media}:{tmdb}", () => FetchAnime(media, tmdb));

    static async Task<JObject> FetchAnime(string media, long tmdb)
    {
        var r = await AnimeCatalog.Resolve(media, tmdb);
        return BuildAnimePayload(media, r);
    }

    static JObject BuildAnimePayload(string media, JObject r)
    {
        var o = new JObject { ["anime"] = new JArray() };
        bool tv = media == "tv";
        if (r != null && (bool?)r["ok"] == true)
            // украинские варианты убираем, только если для этого сезона есть другие (русские); единственный остаётся
            foreach (var s in AnimeCatalog.WithoutBadVoices(((JArray)r["sources"]).Children<JObject>().ToList()))
                ((JArray)o["anime"]).Add(new JObject
                {
                    ["source"] = s["source"], ["release"] = s["release"], ["voice"] = s["voice"], ["season"] = tv ? (int?)s["season"] ?? 0 : 0,
                    ["tier"] = QT((string)s["quality"]), ["eps"] = new JArray(((JArray)s["episodes"]).Children<JObject>().Select(e => (int)e["n"]))
                });
        return o;
    }

    static Task<JObject> PartTorrent(string media, long tmdb, string profileId) => Part($"tr:{profileId}:{media}:{tmdb}", async () =>
    {
        var o = new JObject { ["torrent"] = null, ["tvoices"] = new JArray() };
        bool tv = media == "tv";
        var card = await KpMap.TmdbCard(media, tmdb);
        if (card == null) return o;
        string title = (string)(tv ? (card["original_name"] ?? card["name"]) : (card["original_title"] ?? card["title"]));
        string year = ((string)(tv ? card["first_air_date"] : card["release_date"]) ?? "").Split('-')[0];
        if (string.IsNullOrEmpty(title)) return o;

        var qTask = year.Length == 4 ? CardQuality.Lookup(tmdb, title, year, tv) : Task.FromResult("");
        var vTask = Task.Run(async () =>
        {
            var tr = new JArray();
            string qs = "Query=" + Uri.EscapeDataString(title) + (!tv && year.Length == 4 ? "&year=" + year : "");
            var results = await JacredSearch.Aggregate(qs, applyHideFilter: true, profileId: profileId);
            string nt = AnimeCatalog.Norm(title);
            var cnt = new Dictionary<string, (int n, int tier)>();
            foreach (var r in results.Children<JObject>())
            {
                string t = (string)r["Title"] ?? "";
                if (nt.Length >= 4 && !AnimeCatalog.Norm(t).Contains(nt)) continue;
                if (AnimeCatalog.UkrOnlyRelease(r)) continue;
                if (!tv && year.Length == 4 && !System.Text.RegularExpressions.Regex.IsMatch(t, @"(?<!\d)" + year + @"(?!\d)")) continue;
                if (!(r["info"]?["voices"] is JArray vs)) continue;
                int tier = Math.Max(0, CardQuality.Tier(t));
                int q = (int?)r["info"]?["quality"] ?? 0;
                if (q >= 2160) tier = 3; else if (q >= 1080) tier = Math.Max(tier, 2); else if (q >= 720) tier = Math.Max(tier, 1);
                foreach (var v in vs) { string n = ((string)v ?? "").Trim(); if (n.Length < 2 || n.Length > 40 || AnimeCatalog.BadVoice(n)) continue; var c = cnt.GetValueOrDefault(n); cnt[n] = (c.n + 1, Math.Max(c.tier, tier)); }
            }
            foreach (var x in cnt.OrderByDescending(x => x.Value.n).Take(14))
                tr.Add(new JObject { ["voice"] = x.Key, ["n"] = x.Value.n, ["tier"] = x.Value.tier });
            return tr;
        });
        try { o["tvoices"] = await vTask; } catch { }
        try
        {
            string lab = await qTask;
            int t = CardQuality.TierOfLabel(lab);
            if (t >= 0) o["torrent"] = new JObject { ["tier"] = t, ["label"] = lab, ["coarse"] = tv };
        }
        catch { }
        return o;
    });

    static Task<JObject> PartLift(string media, long tmdb)
    {
        string key = $"lf:{media}:{tmdb}";
        if (!LiftRuntime.IsConfigured || HomeDb.Get("module_lift") != "1" || !ProfilePolicy.SourceEnabled("lift") || Profiles.Current?.Child == true)
            return Task.FromResult(new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray() });
        long now = HomeDb.Now();
        if (liftNegUntil.TryGetValue(key, out long until) && now < until)
            return Task.FromResult(new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray() });
        return Part(key, async () =>
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(5000);
                var b = await LiftMatcher.EnsureMatchedAsync(LiftRuntime.Client, media, tmdb, cts.Token);
                long itemId = (long?)b?["item"] ?? 0;
                if (itemId <= 0)
                    return new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray() };
                var meta = LiftPlaylistCache.Get(itemId, allowStale: false);
                if (meta == null)
                {
                    var pl = await LiftRuntime.Client.Playlist(itemId, cts.Token);
                    if (pl == null)
                    {
                        liftNegUntil[key] = HomeDb.Now() + 600_000;
                        return new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray(), ["_err"] = true };
                    }
                    LiftPlaylistCache.Put(itemId, pl);
                    meta = LiftPlaylistCache.Get(itemId, allowStale: true);
                }
                var eps = new JArray();
                foreach (var s in (meta?["seasons"] as JArray ?? new JArray()).Children<JObject>())
                {
                    int sn = (int?)s["season"] ?? 0;
                    foreach (var e in (s["episodes"] as JArray ?? new JArray()).Children<JObject>())
                    {
                        int en = (int?)e["episode"] ?? 0;
                        if (en > 0) eps.Add(new JObject { ["s"] = sn, ["e"] = en });
                    }
                }
                liftNegUntil.TryRemove(key, out _);
                return new JObject
                {
                    ["item"] = itemId,
                    ["quality"] = (string)b["quality"] ?? "",
                    ["max_quality_height"] = (int?)meta?["max_quality_height"] ?? 0,
                    ["has_vp9"] = (bool?)meta?["has_vp9"] ?? false,
                    ["has_hls"] = (bool?)meta?["has_hls"] ?? false,
                    ["voices"] = meta?["voices"] as JArray ?? new JArray(),
                    ["seasons"] = eps
                };
            }
            catch
            {
                liftNegUntil[key] = HomeDb.Now() + 600_000;
                return new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray(), ["_err"] = true };
            }
        });
    }

    static int LiftTier(JObject lf, int maxHeight)
    {
        if (lf == null || ((long?)lf["item"] ?? 0) <= 0) return -1;
        int cap = maxHeight <= 0 ? 2160 : maxHeight;
        int rec = (int?)lf["max_quality_height"] ?? 0;
        int rawH;
        if (rec > 0) rawH = rec;
        else
        {
            string q = ((string)lf["quality"] ?? "").ToUpperInvariant();
            bool hasVp9 = (bool?)lf["has_vp9"] ?? false;
            bool hasHls = (bool?)lf["has_hls"] ?? false;
            rawH = (q.Contains("4K") || q.Contains("2160")) ? 2160
                : (q.Contains("FHD") || q.Contains("1080")) ? 1080
                : (q.Contains("HD") || q.Contains("720")) ? 720
                : (hasVp9 ? 1080 : hasHls ? 720 : -1);
        }
        if (rawH <= 0) return -1;
        int h = Math.Min(rawH, cap);
        return h >= 2160 ? 3 : h >= 1080 ? 2 : h >= 720 ? 1 : 0;
    }

    // все части вместе (для «Продолжить»)
    static async Task<JObject> Collect(string media, long tmdb, string prof)
    {
        string profileId = Profiles.CurrentId;
        var tk = PartKp(media, tmdb, prof); var ta = PartAnime(media, tmdb); var tt = PartTorrent(media, tmdb, profileId); var tl = PartLift(media, tmdb);
        await Task.WhenAll(tk, ta, tt, tl);
        var o = new JObject { ["kinopub_eps"] = tk.Result["kinopub_eps"] ?? new JArray(), ["anime"] = ta.Result["anime"] ?? new JArray(), ["torrent"] = tt.Result["torrent"], ["tvoices"] = tt.Result["tvoices"] ?? new JArray(), ["lift"] = tl.Result };
        if (tk.Result["kp"] != null) o["kp"] = tk.Result["kp"];
        return o;
    }

    // ------------------------------------------------------------------ маршруты
    // media=tv|movie, tmdb, season/ep — где остановились; next=true — серия досмотрена, нужна следующая
    [HttpGet, AllowAnonymous]
    [Route("home/alts")]
    public async Task<ActionResult> Alts(string media = "tv", long tmdb = 0, int season = 0, int ep = 0, bool next = false, int max_height = 0)
    {
        if ((media != "tv" && media != "movie") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        var data = await Collect(media, tmdb, KpStore.ResolveProfile(Request.Query["profile"].FirstOrDefault()));
        bool tv = media == "tv";

        // все известные серии: (сезон, серия) — для расчёта цели
        var all = new SortedSet<(int s, int e)>();
        foreach (var x in ((JArray)data["kinopub_eps"]).Children<JObject>()) all.Add(((int)x["s"], (int)x["e"]));
        foreach (var x in ((JArray)data["anime"]).Children<JObject>())
            foreach (var n in (JArray)x["eps"]) all.Add(((int?)x["season"] ?? 0, (int)n));
        foreach (var x in ((JArray)(data["lift"]?["seasons"] ?? new JArray())).Children<JObject>())
            all.Add(((int)x["s"], (int)x["e"]));

        int ts = season, te = ep; bool exists = true;
        if (tv)
        {
            if (next)
            {
                te = ep + 1;
                if (!all.Contains((ts, te)))
                {
                    var later = all.Where(z => z.s > ts).ToList();
                    if (later.Count > 0) { ts = later[0].s; te = later[0].e; } else exists = false;
                }
            }
            else if (!all.Contains((ts, te)) && all.Count > 0) exists = false;
        }

        var alts = new JArray();
        var kp = (JArray)data["kinopub_eps"];
        var kpHit = tv ? kp.Children<JObject>().FirstOrDefault(x => (int)x["s"] == ts && (int)x["e"] == te) : kp.Children<JObject>().FirstOrDefault();
        if (kpHit != null && data["kp"] != null)
            alts.Add(new JObject { ["src"] = "kinopub", ["name"] = "Кинопаб", ["tier"] = (int)kpHit["tier"], ["kp"] = (long)data["kp"], ["voices"] = kpHit["voices"] });
        foreach (var a in ((JArray)data["anime"]).Children<JObject>())
        {
            if (tv && (int?)a["season"] != ts) continue;
            if (tv && !((JArray)a["eps"]).Any(n => (int)n == te)) continue;
            alts.Add(new JObject
            {
                ["src"] = "anime", ["name"] = (string)a["source"], ["release"] = a["release"], ["voice"] = a["voice"],
                ["tier"] = (int)a["tier"], ["season"] = a["season"]
            });
        }
        var lf = data["lift"] as JObject;
        long lfItem = (long?)lf?["item"] ?? 0;
        if (lfItem > 0 && (!tv || ((JArray)(lf["seasons"] ?? new JArray())).Children<JObject>().Any(x => (int)x["s"] == ts && (int)x["e"] == te)))
        {
            int lfTier = LiftTier(lf, max_height);
            if (lfTier >= 0)
                alts.Add(new JObject { ["src"] = "lift", ["name"] = "Lift", ["tier"] = lfTier, ["item"] = lfItem, ["voices"] = lf["voices"] ?? new JArray() });
        }
        return Json(new { target = new { season = ts, ep = te, exists }, alts, torrent = data["torrent"] });
    }

    // Максимальное качество одного источника. Части не ждут друг друга: торренты не висят, пока отвечает Кинопаб.
    async Task<JObject> SourceQuality(string part, string media, long tmdb, int maxHeight = 0)
    {
        int[] px = { 480, 720, 1080, 2160 };
        string F(int t) => t < 0 ? null : CardQuality.Labels[t] + " · " + px[t] + "p";
        if (part == "kinopub")
        {
            var kp = await PartKp(media, tmdb, KpStore.ResolveProfile(Request.Query["profile"].FirstOrDefault()));
            int tier = ((JArray)(kp["kinopub_eps"] ?? new JArray())).Children<JObject>().Select(e => (int)e["tier"]).DefaultIfEmpty(-1).Max();
            return new JObject { ["kinopub"] = F(tier) };
        }
        if (part == "anime")
        {
            var an = await PartAnime(media, tmdb);
            int tier = ((JArray)(an["anime"] ?? new JArray())).Children<JObject>().Select(a => (int)a["tier"]).DefaultIfEmpty(-1).Max();
            return new JObject { ["anime"] = F(tier) };
        }
        if (part == "lift")
        {
            var lf = await PartLift(media, tmdb);
            return new JObject { ["lift"] = F(LiftTier(lf, maxHeight)) };
        }
        var tr = await PartTorrent(media, tmdb, Profiles.CurrentId);
        string label = (string)tr["torrent"]?["label"];
        string text = null;
        if (!string.IsNullOrEmpty(label))
        {
            bool hasTier = label.Split(' ').Any(x => Array.IndexOf(CardQuality.Labels, x) >= 0);
            text = hasTier ? label + " · " + px[CardQuality.TierOfLabel(label)] + "p" : label;
        }
        return new JObject { ["torrents"] = text };
    }

    // Максимальное качество по источникам для меню «Источник»: «4K · 2160p», «WEBDL 4K · 2160p», «TS»
    [HttpGet, AllowAnonymous]
    [Route("home/srcq")]
    public async Task<ActionResult> SrcQ(string media = "tv", long tmdb = 0, string part = null, int max_height = 0)
    {
        if ((media != "tv" && media != "movie") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        if (part == "kinopub" || part == "anime" || part == "torrents" || part == "lift") return Json(await SourceQuality(part, media, tmdb, max_height));
        var parts = await Task.WhenAll(SourceQuality("kinopub", media, tmdb, max_height), SourceQuality("anime", media, tmdb, max_height), SourceQuality("torrents", media, tmdb, max_height), SourceQuality("lift", media, tmdb, max_height));
        var all = new JObject();
        foreach (var one in parts) all.Merge(one);
        return Json(all);
    }

    // «FHD WEB-DL», «4K BDRip», «TS»: метка CardQuality в виде «разрешение тип»
    static string PrettyQ(string label)
    {
        if (string.IsNullOrEmpty(label)) return null;
        var toks = label.Split(' ');
        string tier = toks.FirstOrDefault(t => Array.IndexOf(CardQuality.Labels, t) >= 0);
        string type = toks.FirstOrDefault(t => Array.IndexOf(CardQuality.Labels, t) < 0);
        string tp = type switch { "BDRIP" => "BDRip", "WEBDL" => "WEB-DL", "WEBRIP" => "WEBRip", "HDRIP" => "HDRip", "DVD" => "DVDRip", _ => type };
        return string.Join(" ", new[] { tier, tp }.Where(x => !string.IsNullOrEmpty(x)));
    }

    // Озвучки тайтла для карточки; part=kinopub|anime|torrents отдаёт одну часть (клиент запрашивает три параллельно и показывает по мере готовности)
    [HttpGet, AllowAnonymous]
    [Route("home/voices")]
    public async Task<ActionResult> VoicesRoute(string media = "tv", long tmdb = 0, string part = null, int max_height = 0)
    {
        if ((media != "tv" && media != "movie") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        var res = new JObject();
        if (part == null || part == "kinopub")
        {
            var kp = await PartKp(media, tmdb, KpStore.ResolveProfile(Request.Query["profile"].FirstOrDefault()));
            var cnt = new Dictionary<string, int>();
            foreach (var e in ((JArray)(kp["kinopub_eps"] ?? new JArray())).Children<JObject>())
                foreach (var v in (JArray)e["voices"])
                {
                    string n = ((string)v ?? "").Trim();
                    if (string.IsNullOrEmpty(n) || AnimeCatalog.BadVoice(n)) continue;
                    if (System.Text.RegularExpressions.Regex.IsMatch(n, @"(?i)\((?:KAZ|GEO|UZB|UKR|UA|ENG|ORIG|ORIGINAL)\)|(?:^|\W)Original(?:\W|$)")) continue;
                    n = System.Text.RegularExpressions.Regex.Replace(n, @"(?i)\s*\(RUS\)\s*$", "").Trim();
                    if (!string.IsNullOrEmpty(n)) cnt[n] = cnt.GetValueOrDefault(n) + 1;
                }
            res["kinopub"] = new JArray(cnt.OrderByDescending(x => x.Value).Select(x => x.Key).Take(14));
            int kt = ((JArray)(kp["kinopub_eps"] ?? new JArray())).Children<JObject>().Select(e => (int)e["tier"]).DefaultIfEmpty(-1).Max();
            res["kinopub_q"] = kt >= 0 ? CardQuality.Labels[kt] : null;
        }
        if (part == null || part == "anime")
        {
            var an = await PartAnime(media, tmdb);
            var map = new Dictionary<string, (int tier, HashSet<string> src)>();
            foreach (var a in ((JArray)(an["anime"] ?? new JArray())).Children<JObject>())
            {
                string v = AnimeCatalog.VoiceLabel((string)a["voice"]); if (v.Length == 0 || AnimeCatalog.BadVoice(v)) continue;   // в списке на карточке украинские названия не пишем
                int t = (int)a["tier"]; string sname = (string)a["source"] == "AL" ? "AniLibria" : (string)a["source"];
                if (!map.TryGetValue(v, out var cur)) cur = (t, new HashSet<string>());
                cur.src.Add(sname); map[v] = (Math.Max(cur.tier, t), cur.src);
            }
            res["anime"] = new JArray(map.OrderByDescending(x => x.Value.tier).Take(14).Select(x => new JObject { ["voice"] = x.Key, ["tier"] = x.Value.tier, ["src"] = string.Join(", ", x.Value.src) }));
            int at = map.Count == 0 ? -1 : map.Values.Max(v => v.tier);
            res["anime_q"] = at >= 0 ? CardQuality.Labels[at] : null;
        }
        if (part == null || part == "torrents")
        {
            var tr = await PartTorrent(media, tmdb, Profiles.CurrentId);
            res["torrents"] = tr["tvoices"] ?? new JArray();
            res["torrents_q"] = PrettyQ((string)tr["torrent"]?["label"]);
        }
        if (part == null || part == "lift")
        {
            var lf = await PartLift(media, tmdb);
            res["lift"] = lf["voices"] ?? new JArray();
            int lt = LiftTier(lf, max_height);
            res["lift_q"] = lt >= 0 ? CardQuality.Labels[lt] : null;
        }
        return Json(res);
    }
}
