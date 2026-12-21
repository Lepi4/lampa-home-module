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
using System.Text.RegularExpressions;
using System.Threading;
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

    const int MaxPartsCache = 2000;
    static void PrunePartsIfNeeded()
    {
        if (parts.Count <= MaxPartsCache) return;
        foreach (var kv in parts.ToArray().OrderBy(x => x.Value.at).Take(MaxPartsCache / 5))
            parts.TryRemove(kv.Key, out _);
    }
    static void PruneLiftNegIfNeeded(long now)
    {
        if (liftNegUntil.Count <= MaxPartsCache) return;
        foreach (var kv in liftNegUntil.ToArray())
            if (kv.Value <= now) liftNegUntil.TryRemove(kv.Key, out _);
        if (liftNegUntil.Count > MaxPartsCache)
            foreach (var kv in liftNegUntil.ToArray().OrderBy(x => x.Value).Take(MaxPartsCache / 5))
                liftNegUntil.TryRemove(kv.Key, out _);
    }
    static readonly ConcurrentDictionary<string, long> liftNegUntil = new();
    static readonly System.Threading.SemaphoreSlim onlineProbeGate = new(1, 1);
    public static void InvalidateAnime(string media, long tmdb) => parts.TryRemove($"an:{media}:{tmdb}", out _);
    public static void InvalidateLift(string media, long tmdb) { parts.TryRemove($"lf:{media}:{tmdb}", out _); liftNegUntil.TryRemove($"lf:{media}:{tmdb}", out _); }
    internal static void ClearPartsByPrefix(string prefix)
    {
        foreach (var k in parts.Keys)
            if (k.StartsWith(prefix, StringComparison.Ordinal))
                parts.TryRemove(k, out _);
        if (prefix == "lf:") liftNegUntil.Clear();
    }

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
        PrunePartsIfNeeded();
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
        if (KpBrowser.CaptureEnabled && !KpBrowser.HasAnyUsableSlot()) return o;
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

    static int EffectiveCap(int queryMaxH)
        => DeviceStore.CombineCap(DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device), queryMaxH);

    static int CapTier(int tier, int cap)
    {
        if (tier < 0 || cap <= 0 || cap >= 2160) return tier;
        int maxTier = cap >= 1080 ? 2 : 1;
        return Math.Min(tier, maxTier);
    }

    static Task<JObject> PartTorrent(string media, long tmdb, string profileId, int cap = 0) => Part($"tr:{profileId}:{cap}:{media}:{tmdb}", async () =>
    {
        var o = new JObject { ["torrent"] = null, ["tvoices"] = new JArray() };
        bool tv = media == "tv";
        var card = await KpMap.TmdbCard(media, tmdb);
        if (card == null) return o;
        string title = (string)(tv ? (card["original_name"] ?? card["name"]) : (card["original_title"] ?? card["title"]));
        string year = ((string)(tv ? card["first_air_date"] : card["release_date"]) ?? "").Split('-')[0];
        if (string.IsNullOrEmpty(title)) return o;

        int minH = TorrentQuality.MinQualityHeight();
        bool filterQ = cap > 0 || minH > 0;
        var qTask = (!filterQ && year.Length == 4) ? CardQuality.Lookup(tmdb, title, year, tv) : Task.FromResult("");
        var vTask = Task.Run(async () =>
        {
            var tr = new JArray();
            string qs = "Query=" + Uri.EscapeDataString(title) + (!tv && year.Length == 4 ? "&year=" + year : "");
            var results = await JacredSearch.Aggregate(qs, applyHideFilter: true, profileId: profileId);
            string nt = AnimeCatalog.Norm(title);
            var cnt = new Dictionary<string, (int n, int tier)>();
            string bestLab = "";
            int bestScore = -1;
            foreach (var r in results.Children<JObject>())
            {
                string t = (string)r["Title"] ?? "";
                if (nt.Length >= 4 && !AnimeCatalog.Norm(t).Contains(nt)) continue;
                if (AnimeCatalog.UkrOnlyRelease(r)) continue;
                if (!tv && year.Length == 4 && !System.Text.RegularExpressions.Regex.IsMatch(t, @"(?<!\d)" + year + @"(?!\d)")) continue;
                if (!TorrentQuality.AllowedForCap(r, cap, minH, strictUnknown: true)) continue;
                int q = (int?)r["info"]?["quality"] ?? 0;
                if (filterQ)
                {
                    var (dl, ds) = CardQuality.Describe(t, q);
                    if (ds > bestScore) { bestScore = ds; bestLab = dl; }
                }
                if (!(r["info"]?["voices"] is JArray vs)) continue;
                int tier = Math.Max(0, CardQuality.Tier(t));
                if (q >= 2160) tier = 3; else if (q >= 1080) tier = Math.Max(tier, 2); else if (q >= 720) tier = Math.Max(tier, 1);
                tier = CapTier(tier, cap);
                foreach (var v in vs) { string n = ((string)v ?? "").Trim(); if (n.Length < 2 || n.Length > 40 || AnimeCatalog.BadVoice(n)) continue; var c = cnt.GetValueOrDefault(n); cnt[n] = (c.n + 1, Math.Max(c.tier, tier)); }
            }
            foreach (var x in cnt.OrderByDescending(x => x.Value.n).Take(14))
                tr.Add(new JObject { ["voice"] = x.Key, ["n"] = x.Value.n, ["tier"] = x.Value.tier });
            return (tr, bestLab);
        });
        string filteredLab = "";
        try { var vr = await vTask; o["tvoices"] = vr.tr; filteredLab = vr.bestLab; } catch { }
        try
        {
            string lab = filterQ ? filteredLab : await qTask;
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
                        PruneLiftNegIfNeeded(HomeDb.Now());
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
                PruneLiftNegIfNeeded(HomeDb.Now());
                return new JObject { ["voices"] = new JArray(), ["seasons"] = new JArray(), ["_err"] = true };
            }
        });
    }

    static int LiftTier(JObject lf, int maxHeight)
    {
        if (lf == null || ((long?)lf["item"] ?? 0) <= 0) return -1;
        int minH = TorrentQuality.MinQualityHeight();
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
        if (minH > 0 && h < minH) return -1;
        return h >= 2160 ? 3 : h >= 1080 ? 2 : h >= 720 ? 1 : 0;
    }

    static readonly HttpClient collapsHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    }) { BaseAddress = new Uri("http://127.0.0.1:9118"), Timeout = TimeSpan.FromSeconds(12) };

    static string RelCollapsUrl(string u)
    {
        if (string.IsNullOrWhiteSpace(u)) return "";
        return Regex.Replace(u.Trim(), @"^https?://(?:127\.0\.0\.1|localhost)(?::\d+)?", "", RegexOptions.IgnoreCase);
    }

    static List<string> ParseCollapsVoices(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => v.Trim())
            .Where(v => !string.IsNullOrEmpty(v) && !AnimeCatalog.BadVoice(v))
            .Distinct()
            .Take(14)
            .ToList();
    }

    static async Task<JObject> CollapsJsonAsync(string pathAndQuery)
    {
        using var resp = await collapsHttp.GetAsync(pathAndQuery);
        if ((int)resp.StatusCode != 200) return null;
        string body = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart().StartsWith("<")) return null;
        return JObject.Parse(body);
    }

    static Task<JObject> PartCollaps(string media, long tmdb)
    {
        if (!ProfilePolicy.SourceEnabled("online"))
            return Task.FromResult(new JObject { ["ok"] = false, ["voices"] = new JArray(), ["seasons"] = new JArray() });
        return Part($"cl:{media}:{tmdb}", async () =>
        {
        var empty = new JObject { ["ok"] = false, ["voices"] = new JArray(), ["seasons"] = new JArray() };
        var card = await KpMap.TmdbCard(media, tmdb);
        string ru = ((string)(card?["title"] ?? card?["name"]) ?? "").Trim();
        string orig = ((string)(card?["original_title"] ?? card?["original_name"]) ?? ru).Trim();
        string dateStr = (string)(card?["release_date"] ?? card?["first_air_date"]) ?? "";
        int year = dateStr.Length >= 4 && int.TryParse(dateStr[..4], out int y) ? y : 0;
        var ext = await KpMap.TmdbRaw($"{media}/{tmdb}/external_ids");
        string imdb = ((string)ext?["imdb_id"] ?? "").Trim();
        if (string.IsNullOrEmpty(imdb) && string.IsNullOrEmpty(ru) && string.IsNullOrEmpty(orig)) return empty;

        string q = $"imdb_id={Uri.EscapeDataString(imdb)}&kinopoisk_id=0&title={Uri.EscapeDataString(ru)}&original_title={Uri.EscapeDataString(orig)}&rjson=true";
        JObject top = await CollapsJsonAsync("/lite/collaps?" + q);
        if (top == null) return empty;

        long orid = 0;
        if ((string)top["type"] == "similar" && top["data"] is JArray simArr)
        {
            var bases = new[] { ru, orig }.Where(x => !string.IsNullOrEmpty(x)).Select(AnimeCatalog.Norm).Where(x => x.Length > 0).ToArray();
            JObject chosen = null;
            foreach (var it in simArr.Children<JObject>())
            {
                string st = ((string)it["title"] ?? "").Trim();
                int sy = int.TryParse((string)it["year"], out int yy) ? yy : 0;
                if (year > 0 && sy > 0 && Math.Abs(year - sy) > 1) continue;
                string nt = AnimeCatalog.Norm(st);
                if (bases.Length > 0 && !bases.Any(b => nt == b || (b.Length >= 3 && nt.Contains(b)) || (nt.Length >= 3 && b.Contains(nt)))) continue;
                chosen = it; break;
            }
            if (chosen == null) return empty;
            string rel = RelCollapsUrl((string)chosen["url"]);
            if (string.IsNullOrEmpty(rel)) return empty;
            if (!rel.Contains("rjson=")) rel += (rel.Contains('?') ? "&" : "?") + "rjson=true";
            var mOrid = Regex.Match(rel, @"[?&]orid=(\d+)");
            if (mOrid.Success) long.TryParse(mOrid.Groups[1].Value, out orid);
            top = await CollapsJsonAsync(rel);
            if (top == null) return empty;
        }

        string tp = (string)top["type"] ?? "";
        var voices = new List<string>();
        var seasons = new JArray();
        int tier = 1;

        if (tp == "movie" && top["data"] is JArray mData && mData.Count > 0)
        {
            var first = mData[0] as JObject;
            voices = ParseCollapsVoices((string)(first?["voice_name"] ?? first?["voice"] ?? first?["translate"]));
            string u = (string)(first?["url"] ?? first?["stream"] ?? first?["link"]) ?? "";
            if (u.Contains(".mpd", StringComparison.OrdinalIgnoreCase) || (int?)first?["maxquality"] >= 1080) tier = 2;
            seasons.Add(new JObject { ["s"] = 0, ["episodes"] = new JArray(new JObject { ["n"] = 1, ["title"] = ru }) });
        }
        else if (tp == "season" && top["data"] is JArray sData)
        {
            using var gate = new SemaphoreSlim(4);
            var seasonTasks = sData.Children<JObject>().Take(30).Select(async sObj =>
            {
                await gate.WaitAsync();
                try
                {
                    string sUrl = RelCollapsUrl((string)sObj["url"]);
                    int sn = (int?)(sObj["id"] ?? sObj["s"]) ?? 0;
                    if (sn <= 0 && !string.IsNullOrEmpty(sUrl))
                    {
                        var ms = Regex.Match(sUrl, @"[?&]s=(\d+)");
                        if (ms.Success) int.TryParse(ms.Groups[1].Value, out sn);
                    }
                    if (string.IsNullOrEmpty(sUrl)) return (sn, (JObject)null);
                    if (!sUrl.Contains("rjson=")) sUrl += (sUrl.Contains('?') ? "&" : "?") + "rjson=true";
                    return (sn, await CollapsJsonAsync(sUrl));
                }
                finally { gate.Release(); }
            });
            var loaded = await Task.WhenAll(seasonTasks);
            var vset = new HashSet<string>();
            foreach (var (sn, sj) in loaded.OrderBy(x => x.sn))
            {
                if (sj?["data"] is not JArray epArr || epArr.Count == 0) continue;
                var eps = new JArray();
                foreach (var ep in epArr.Children<JObject>())
                {
                    int en = (int?)(ep["e"] ?? ep["id"]) ?? (eps.Count + 1);
                    string et = ((string)ep["name"] ?? (string)ep["title"] ?? "").Trim();
                    eps.Add(new JObject { ["n"] = en, ["title"] = et });
                    foreach (var v in ParseCollapsVoices((string)(ep["voice_name"] ?? ep["voice"] ?? ep["translate"])))
                        if (vset.Add(v) && voices.Count < 14) voices.Add(v);
                }
                if (eps.Count > 0) seasons.Add(new JObject { ["s"] = sn, ["episodes"] = eps });
            }
        }
        else if (tp == "episode" && top["data"] is JArray eData && eData.Count > 0)
        {
            var eps = new JArray();
            var vset = new HashSet<string>();
            foreach (var ep in eData.Children<JObject>())
            {
                int en = (int?)(ep["e"] ?? ep["id"]) ?? (eps.Count + 1);
                string et = ((string)ep["name"] ?? (string)ep["title"] ?? "").Trim();
                eps.Add(new JObject { ["n"] = en, ["title"] = et });
                foreach (var v in ParseCollapsVoices((string)(ep["voice_name"] ?? ep["voice"] ?? ep["translate"])))
                    if (vset.Add(v) && voices.Count < 14) voices.Add(v);
            }
            if (eps.Count > 0) seasons.Add(new JObject { ["s"] = 1, ["episodes"] = eps });
        }

        if (seasons.Count == 0) return empty;
        return new JObject
        {
            ["ok"] = true,
            ["imdb"] = imdb,
            ["orid"] = orid,
            ["title"] = ru,
            ["orig"] = orig,
            ["tier"] = tier,
            ["voices"] = new JArray(voices),
            ["seasons"] = seasons
        };
        });
    }

    static async Task<bool> CollapsAllowedForProfile(string media, long tmdb)
    {
        if (!ProfilePolicy.SourceEnabled("online")) return false;
        if (!Profiles.Enabled) return true;
        if (Profiles.Current?.Child != true) return true;
        var filtered = await ProfilePolicy.Filter(new JObject { ["results"] = new JArray(new JObject { ["id"] = tmdb, ["media_type"] = media }) }) as JObject;
        return (filtered?["results"] as JArray)?.Count > 0;
    }

    [HttpGet, AllowAnonymous]
    [Route("home/collaps/resolve")]
    public async Task<ActionResult> CollapsResolve(string media = "tv", long tmdb = 0)
    {
        if ((media != "tv" && media != "movie") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        if (!await CollapsAllowedForProfile(media, tmdb)) return Json(new { ok = false, blocked = true, voices = new JArray(), seasons = new JArray() });
        return Json(await PartCollaps(media, tmdb));
    }

    [HttpGet, AllowAnonymous]
    [Route("home/collaps/play")]
    public async Task<ActionResult> CollapsPlay(string media = "tv", long tmdb = 0, int s = 0, int e = 1)
    {
        if ((media != "tv" && media != "movie") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        if (!await CollapsAllowedForProfile(media, tmdb)) return Json(new { ok = false, error = "blocked" }, 403);
        var meta = await PartCollaps(media, tmdb);
        if ((bool?)meta["ok"] != true) return Json(new { ok = false, error = "not_found" }, 404);

        string imdb = (string)meta["imdb"] ?? "";
        long orid = (long?)meta["orid"] ?? 0;
        string ru = (string)meta["title"] ?? "";
        string orig = (string)meta["orig"] ?? ru;
        string q = $"imdb_id={Uri.EscapeDataString(imdb)}&kinopoisk_id=0&orid={orid}&title={Uri.EscapeDataString(ru)}&original_title={Uri.EscapeDataString(orig)}&s={(media == "tv" ? s : -1)}&rjson=true";
        var top = await CollapsJsonAsync("/lite/collaps?" + q);
        var data = top?["data"] as JArray;
        if (data == null || data.Count == 0) return Json(new { ok = false, error = "stream_unavailable" }, 502);

        JObject pick = media == "movie"
            ? data[0] as JObject
            : data.Children<JObject>().FirstOrDefault(d => (int?)(d["e"] ?? d["id"]) == e) ?? data.Children<JObject>().ElementAtOrDefault(Math.Max(0, e - 1));
        if (pick == null) return Json(new { ok = false, error = "episode_not_found" }, 404);

        string streamUrl = RelCollapsUrl((string)(pick["url"] ?? pick["stream"] ?? pick["link"]));
        if (string.IsNullOrEmpty(streamUrl)) return Json(new { ok = false, error = "empty_url" }, 502);

        var subs = new JArray();
        if (pick["subtitles"] is JArray rawSubs)
        {
            foreach (var sub in rawSubs.Children<JObject>())
            {
                string su = RelCollapsUrl((string)sub["url"]);
                if (!string.IsNullOrEmpty(su))
                    subs.Add(new JObject { ["label"] = (string)sub["label"] ?? "Sub", ["url"] = su });
            }
        }
        string hash = media == "tv" ? KpBridge.EpisodeHash(s, e, orig) : KpBridge.LampaHash(orig);
        return Json(new
        {
            ok = true,
            url = streamUrl,
            subtitles = subs,
            voices = meta["voices"] ?? new JArray(),
            title = ru,
            season = s,
            ep = e,
            hash
        });
    }

    static object OnlineAdminStatus()
    {
        bool enabled = HomeDb.Get("module_online") != "0";
        var profiles = new List<object>();
        try
        {
            foreach (var p in Profiles.List().Children<JObject>())
            {
                bool ownFlag = (bool?)p["settings"]?["sources"]?["online"] ?? true;
                profiles.Add(new { id = (string)p["id"], name = (string)p["name"] ?? (string)p["id"], online = ownFlag, effective = enabled && ownFlag });
            }
        }
        catch { }
        return new { enabled, profiles };
    }

    [HttpGet, AllowAnonymous, Route("home/admin/online")]
    public ActionResult AdminOnlineGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        return Json(OnlineAdminStatus());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/online")]
    public async Task<ActionResult> AdminOnlineSet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        JObject b;
        try { using var sr = new System.IO.StreamReader(Request.Body); b = JObject.Parse(await sr.ReadToEndAsync()); }
        catch { return Json(new { error = "bad_json" }, 400); }
        if (b["enabled"] == null || b["enabled"].Type != JTokenType.Boolean)
            return Json(new { error = "bad_enabled" }, 400);
        HomeDb.Set("module_online", (bool)b["enabled"] ? "1" : "0");
        ClearPartsByPrefix("cl:");
        return Json(OnlineAdminStatus());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/online/probe")]
    public async Task<ActionResult> AdminOnlineProbe()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        if (!await onlineProbeGate.WaitAsync(0)) return Json(new { error = "probe_busy" }, 429);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var cts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            const string path = "/lite/collaps?imdb_id=tt0133093&kinopoisk_id=301&title=%D0%9C%D0%B0%D1%82%D1%80%D0%B8%D1%86%D0%B0&original_title=The+Matrix&rjson=true";
            using var resp = await collapsHttp.GetAsync(path, cts.Token);
            int status = (int)resp.StatusCode;
            string body = await resp.Content.ReadAsStringAsync(cts.Token);
            sw.Stop();
            int items = 0;
            bool ok = false;
            string err = null;
            if (status == 200 && !string.IsNullOrWhiteSpace(body) && !body.TrimStart().StartsWith("<"))
            {
                try
                {
                    var j = JObject.Parse(body);
                    if (j["data"] is JArray arr) { items = arr.Count; ok = items > 0; }
                    else err = "empty_data";
                }
                catch (Exception ex) { err = ex.GetType().Name; }
            }
            else if (status != 200) err = "http_" + status;
            else err = "invalid_body";
            return Json(new { ok, status, ms = sw.ElapsedMilliseconds, items, error = err });
        }
        catch (OperationCanceledException) { return Json(new { ok = false, status = 0, ms = sw.ElapsedMilliseconds, items = 0, error = "timeout" }); }
        catch (Exception ex) { return Json(new { ok = false, status = 0, ms = sw.ElapsedMilliseconds, items = 0, error = ex.GetType().Name }); }
        finally { onlineProbeGate.Release(); }
    }

    static async Task<JObject> PartTeamPlay(string media, long tmdb)
    {
        var empty = new JObject { ["ok"] = false, ["voices"] = new JArray(), ["variants"] = new JArray(), ["seasons"] = new JArray() };
        if (!TeamPlayRuntime.IsEnabled || !ProfilePolicy.SourceEnabled("teamplay"))
            return empty;
        var e = TeamPlayStore.Get(media, tmdb);
        bool needsResolve = e == null || (media == "movie" && e.Variants.Count == 0) || (media == "tv" && (e.Seasons?.Count ?? 0) == 0);
        if (needsResolve && TeamPlayStore.LoadAuth() != null)
        {
            var slotSt = await TeamPlaySlots.TotalStatusAsync(Profiles.Current?.Device);
            if (!slotSt.full)
            {
                try
                {
                    using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
                    e = await TeamPlayScanner.EnsureResolvedAsync(media, tmdb, cts.Token) ?? e;
                }
                catch { }
            }
        }
        if (e == null || !e.Entitled) return empty;
        var vars = new JArray(e.Variants.Select(v => new JObject
        {
            ["asset_id"] = v.AssetId, ["height"] = v.Height, ["label"] = v.Label,
            ["codec"] = v.Codec, ["duration_sec"] = v.DurationSec,
            ["audio_languages"] = new JArray(v.AudioLanguages), ["order_idx"] = v.OrderIdx
        }));
        var voices = (e.Voices ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
        if (voices.Count == 0)
        {
            var langs = e.Variants.SelectMany(v => v.AudioLanguages ?? Array.Empty<string>()).Distinct(StringComparer.OrdinalIgnoreCase);
            foreach (var l in langs)
            {
                if (l.StartsWith("ru", StringComparison.OrdinalIgnoreCase)) { if (!voices.Contains("Русский")) voices.Add("Русский"); }
                else if (l.StartsWith("en", StringComparison.OrdinalIgnoreCase)) { if (!voices.Contains("Английский")) voices.Add("Английский"); }
            }
            if (voices.Count == 0 && (e.Variants.Count > 0 || (e.Seasons?.Count ?? 0) > 0)) voices.Add("Русский");
        }
        return new JObject
        {
            ["ok"] = true, ["title"] = e.Title, ["slug"] = e.Slug,
            ["variants"] = vars, ["seasons"] = e.Seasons ?? new JArray(),
            ["voices"] = new JArray(voices)
        };
    }

    static int TeamPlayTier(JObject tp, int maxHeight)
    {
        if ((bool?)tp?["ok"] != true) return -1;
        var vars = TeamPlayStore.ParseVariants((tp["variants"] as JArray)?.ToString() ?? "[]");
        if (vars.Count == 0)
            return ((tp["seasons"] as JArray)?.Count ?? 0) > 0 ? 2 : -1;
        var picked = TeamPlayStore.SelectVariant(vars, maxHeight);
        if (picked == null) return -1;
        return picked.Height >= 2160 ? 3 : picked.Height >= 1080 ? 2 : picked.Height >= 720 ? 1 : 0;
    }

    // все части вместе (для «Продолжить»)
    static async Task<JObject> Collect(string media, long tmdb, string prof, int cap = 0)
    {
        string profileId = Profiles.CurrentId;
        var tk = PartKp(media, tmdb, prof); var ta = PartAnime(media, tmdb); var tt = PartTorrent(media, tmdb, profileId, cap); var tl = PartLift(media, tmdb); var tc = PartCollaps(media, tmdb); var tp = PartTeamPlay(media, tmdb);
        await Task.WhenAll(tk, ta, tt, tl, tc, tp);
        var o = new JObject { ["kinopub_eps"] = tk.Result["kinopub_eps"] ?? new JArray(), ["anime"] = ta.Result["anime"] ?? new JArray(), ["torrent"] = tt.Result["torrent"], ["tvoices"] = tt.Result["tvoices"] ?? new JArray(), ["lift"] = tl.Result, ["collaps"] = tc.Result, ["teamplay"] = tp.Result };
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
        int cap = EffectiveCap(max_height);
        var data = await Collect(media, tmdb, KpStore.ResolveProfile(Request.Query["profile"].FirstOrDefault()), cap);
        bool tv = media == "tv";

        // все известные серии: (сезон, серия) — для расчёта цели
        var all = new SortedSet<(int s, int e)>();
        foreach (var x in ((JArray)data["kinopub_eps"]).Children<JObject>()) all.Add(((int)x["s"], (int)x["e"]));
        foreach (var x in ((JArray)data["anime"]).Children<JObject>())
            foreach (var n in (JArray)x["eps"]) all.Add(((int?)x["season"] ?? 0, (int)n));
        foreach (var x in ((JArray)(data["lift"]?["seasons"] ?? new JArray())).Children<JObject>())
            all.Add(((int)x["s"], (int)x["e"]));
        foreach (var sObj in ((JArray)(data["collaps"]?["seasons"] ?? new JArray())).Children<JObject>())
        {
            int sn = (int?)sObj["s"] ?? 0;
            foreach (var epObj in (sObj["episodes"] as JArray ?? new JArray()).Children<JObject>())
                all.Add((sn, (int?)epObj["n"] ?? 1));
        }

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
        {
            int kpMinTier = TorrentQuality.MinQualityHeight() >= 1080 ? 2 : (TorrentQuality.MinQualityHeight() > 0 ? 1 : 0);
            int kpTier = CapTier((int)kpHit["tier"], cap);
            if (kpTier >= kpMinTier)
                alts.Add(new JObject { ["src"] = "kinopub", ["name"] = "Кинопаб", ["tier"] = kpTier, ["kp"] = (long)data["kp"], ["voices"] = kpHit["voices"] });
        }
        foreach (var a in ((JArray)data["anime"]).Children<JObject>())
        {
            if (tv && (int?)a["season"] != ts) continue;
            if (tv && !((JArray)a["eps"]).Any(n => (int)n == te)) continue;
            alts.Add(new JObject
            {
                ["src"] = "anime", ["name"] = (string)a["source"], ["release"] = a["release"], ["voice"] = a["voice"],
                ["tier"] = CapTier((int)a["tier"], cap), ["season"] = a["season"]
            });
        }
        var lf = data["lift"] as JObject;
        long lfItem = (long?)lf?["item"] ?? 0;
        if (lfItem > 0 && (!tv || ((JArray)(lf["seasons"] ?? new JArray())).Children<JObject>().Any(x => (int)x["s"] == ts && (int)x["e"] == te)))
        {
            int lfTier = LiftTier(lf, cap);
            if (lfTier >= 0)
                alts.Add(new JObject { ["src"] = "lift", ["name"] = "Lift", ["tier"] = lfTier, ["item"] = lfItem, ["voices"] = lf["voices"] ?? new JArray() });
        }
        var tpObj = data["teamplay"] as JObject;
        if ((bool?)tpObj?["ok"] == true)
        {
            var slotSt = await TeamPlaySlots.TotalStatusAsync(Profiles.Current?.Device);
            if (slotSt.full)
            {
                alts.Add(new JObject { ["src"] = "teamplay", ["name"] = "TV.TEAM", ["tier"] = -1, ["slots_busy"] = true, ["reason"] = "слоты воспроизведения заняты" });
            }
            else
            {
                int tpTier = TeamPlayTier(tpObj, cap);
                bool tpHas = !tv || ((JArray)(tpObj["seasons"] ?? new JArray()))
                    .Children<JObject>()
                    .Any(sObj => ((int?)sObj["season"] ?? (int?)sObj["s"] ?? 0) == ts && ((sObj["episodes"] as JArray) ?? new JArray()).Children<JObject>().Any(epObj => ((int?)epObj["episode"] ?? (int?)epObj["e"] ?? 0) == te));
                if (tpTier >= 0 && tpHas)
                    alts.Add(new JObject { ["src"] = "teamplay", ["name"] = "TV.TEAM", ["tier"] = tpTier, ["voices"] = tpObj["voices"] ?? new JArray() });
            }
        }
        var cl = data["collaps"] as JObject;
        if ((bool?)cl?["ok"] == true)
        {
            var cSeasons = cl["seasons"] as JArray ?? new JArray();
            bool hasTarget = !tv || cSeasons.Children<JObject>().Any(sObj => (int?)sObj["s"] == ts && (sObj["episodes"] as JArray ?? new JArray()).Children<JObject>().Any(epObj => (int?)epObj["n"] == te));
            if (hasTarget)
                alts.Add(new JObject { ["src"] = "collaps", ["name"] = "Collaps", ["tier"] = CapTier((int?)cl["tier"] ?? 1, cap), ["voices"] = cl["voices"] ?? new JArray() });
        }
        return Json(new { target = new { season = ts, ep = te, exists }, alts, torrent = data["torrent"] });
    }

    // Максимальное качество одного источника. Части не ждут друг друга: торренты не висят, пока отвечает Кинопаб.
    async Task<JObject> SourceQuality(string part, string media, long tmdb, int maxHeight = 0)
    {
        int cap = EffectiveCap(maxHeight);
        int[] px = { 480, 720, 1080, 2160 };
        string F(int t) => t < 0 ? null : CardQuality.Labels[t] + " · " + px[t] + "p";
        if (part == "kinopub")
        {
            var kp = await PartKp(media, tmdb, KpStore.ResolveProfile(Request.Query["profile"].FirstOrDefault()));
            int kpMinTier = TorrentQuality.MinQualityHeight() >= 1080 ? 2 : (TorrentQuality.MinQualityHeight() > 0 ? 1 : 0);
            int rawKpTier = ((JArray)(kp["kinopub_eps"] ?? new JArray())).Children<JObject>().Select(e => (int)e["tier"]).DefaultIfEmpty(-1).Max();
            int tier = CapTier(rawKpTier, cap);
            if (tier < kpMinTier) tier = -1;
            return new JObject { ["kinopub"] = F(tier) };
        }
        if (part == "anime")
        {
            var an = await PartAnime(media, tmdb);
            int tier = CapTier(((JArray)(an["anime"] ?? new JArray())).Children<JObject>().Select(a => (int)a["tier"]).DefaultIfEmpty(-1).Max(), cap);
            return new JObject { ["anime"] = F(tier) };
        }
        if (part == "lift")
        {
            var lf = await PartLift(media, tmdb);
            return new JObject { ["lift"] = F(LiftTier(lf, cap)) };
        }
        if (part == "teamplay")
        {
            var slotSt = await TeamPlaySlots.TotalStatusAsync(Profiles.Current?.Device);
            if (slotSt.full)
                return new JObject { ["teamplay"] = "слоты воспроизведения заняты" };
            var tp = await PartTeamPlay(media, tmdb);
            return new JObject { ["teamplay"] = F(TeamPlayTier(tp, cap)) };
        }
        if (part == "collaps")
        {
            var cl = await PartCollaps(media, tmdb);
            int ct = (bool?)cl["ok"] == true ? CapTier((int?)cl["tier"] ?? 1, cap) : -1;
            return new JObject { ["collaps"] = F(ct) };
        }
        var tr = await PartTorrent(media, tmdb, Profiles.CurrentId, cap);
        string label = CardQuality.CapLabel((string)tr["torrent"]?["label"], cap);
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
        if (part == "kinopub" || part == "anime" || part == "torrents" || part == "lift" || part == "collaps" || part == "teamplay") return Json(await SourceQuality(part, media, tmdb, max_height));
        var parts = await Task.WhenAll(SourceQuality("kinopub", media, tmdb, max_height), SourceQuality("anime", media, tmdb, max_height), SourceQuality("torrents", media, tmdb, max_height), SourceQuality("lift", media, tmdb, max_height), SourceQuality("collaps", media, tmdb, max_height), SourceQuality("teamplay", media, tmdb, max_height));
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
        int cap = EffectiveCap(max_height);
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
            int kpMinTier = TorrentQuality.MinQualityHeight() >= 1080 ? 2 : (TorrentQuality.MinQualityHeight() > 0 ? 1 : 0);
            int rawKt = ((JArray)(kp["kinopub_eps"] ?? new JArray())).Children<JObject>().Select(e => (int)e["tier"]).DefaultIfEmpty(-1).Max();
            int kt = CapTier(rawKt, cap);
            if (kt < kpMinTier) kt = -1;
            res["kinopub_q"] = kt >= 0 ? CardQuality.Labels[kt] : null;
        }
        if (part == null || part == "anime")
        {
            var an = await PartAnime(media, tmdb);
            var map = new Dictionary<string, (int tier, HashSet<string> src)>();
            foreach (var a in ((JArray)(an["anime"] ?? new JArray())).Children<JObject>())
            {
                string v = AnimeCatalog.VoiceLabel((string)a["voice"]); if (v.Length == 0 || AnimeCatalog.BadVoice(v)) continue;   // в списке на карточке украинские названия не пишем
                int t = CapTier((int)a["tier"], cap); string sname = (string)a["source"] == "AL" ? "AniLibria" : (string)a["source"];
                if (!map.TryGetValue(v, out var cur)) cur = (t, new HashSet<string>());
                cur.src.Add(sname); map[v] = (Math.Max(cur.tier, t), cur.src);
            }
            res["anime"] = new JArray(map.OrderByDescending(x => x.Value.tier).Take(14).Select(x => new JObject { ["voice"] = x.Key, ["tier"] = x.Value.tier, ["src"] = string.Join(", ", x.Value.src) }));
            int at = map.Count == 0 ? -1 : map.Values.Max(v => v.tier);
            res["anime_q"] = at >= 0 ? CardQuality.Labels[at] : null;
        }
        if (part == null || part == "torrents")
        {
            var tr = await PartTorrent(media, tmdb, Profiles.CurrentId, cap);
            res["torrents"] = tr["tvoices"] ?? new JArray();
            res["torrents_q"] = PrettyQ(CardQuality.CapLabel((string)tr["torrent"]?["label"], cap));
        }
        if (part == null || part == "lift")
        {
            var lf = await PartLift(media, tmdb);
            res["lift"] = lf["voices"] ?? new JArray();
            int lt = LiftTier(lf, cap);
            res["lift_q"] = lt >= 0 ? CardQuality.Labels[lt] : null;
        }
        if (part == null || part == "teamplay")
        {
            var tp = await PartTeamPlay(media, tmdb);
            res["teamplay"] = tp["voices"] ?? new JArray();
            int tpt = TeamPlayTier(tp, cap);
            res["teamplay_q"] = tpt >= 0 ? CardQuality.Labels[tpt] : null;
        }
        if (part == null || part == "collaps")
        {
            var cl = await PartCollaps(media, tmdb);
            res["collaps"] = cl["voices"] ?? new JArray();
            int ct = (bool?)cl["ok"] == true ? CapTier((int?)cl["tier"] ?? 1, cap) : -1;
            res["collaps_q"] = ct >= 0 ? CardQuality.Labels[ct] : null;
        }
        return Json(res);
    }
}
