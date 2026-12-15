using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

public static class LiftPlaylistCache
{
    const long TtlMs = 4L * 3600_000;
    const long BaseRefreshCooldownMs = 20L * 60_000;
    const long MaxRefreshCooldownMs = 4L * 3600_000;
    static readonly ConcurrentDictionary<long, (long at, JObject meta)> Ram = new();
    static readonly SemaphoreSlim RefreshGate = new(2, 2);
    static readonly ConcurrentDictionary<long, byte> RefreshInFlight = new();
    static readonly ConcurrentDictionary<long, (long at, long cooldownMs, int lastCount)> RefreshCooldown = new();

    public static JObject ExtractMeta(long item, JObject playlist)
    {
        bool movie = playlist["streams"] is JObject;
        var seasons = new JArray();
        JObject sampleEntry = movie ? playlist : null;
        if (!movie && playlist["seasons"] is JArray arr)
        {
            foreach (var s in arr.Children<JObject>())
            {
                if (!int.TryParse(s["season"]?.ToString(), out int sn) || sn < 0) continue;
                var eps = new JArray();
                foreach (var e in (s["episodes"] as JArray ?? new JArray()).Children<JObject>())
                {
                    if (!int.TryParse(e["episode"]?.ToString(), out int en) || en < 1) continue;
                    if (e["audio"] is JObject || e["streams"] is JObject) sampleEntry = e;
                    eps.Add(new JObject
                    {
                        ["episode"] = en,
                        ["title"] = (string)e["title"] ?? $"Серия {en}",
                        ["duration"] = (int?)e["duration"] ?? 0
                    });
                }
                if (eps.Count > 0) seasons.Add(new JObject { ["season"] = sn, ["episodes"] = eps });
            }
        }
        var streams = sampleEntry?["streams"] as JObject;
        bool hasVp9 = !string.IsNullOrEmpty((string)streams?["dash_vp9"]);
        bool hasHls = !string.IsNullOrEmpty((string)streams?["hls"]);
        var voices = new JArray();
        try
        {
            var audioObj = sampleEntry?["audio"] as JObject;
            var rawVoices = new List<JObject>();
            if (audioObj?["names"] is JArray aNames)
            {
                var visible = audioObj["visible"] as JArray;
                for (int i = 0; i < aNames.Count; i++)
                {
                    if (aNames[i].Type != JTokenType.String) continue;
                    if (visible != null && i < visible.Count && visible[i].Type == JTokenType.Boolean && !(bool)visible[i]) continue;
                    string n = ((string)aNames[i] ?? "").Trim();
                    if (!string.IsNullOrEmpty(n))
                        rawVoices.Add(new JObject { ["name"] = n, ["language"] = "" });
                }
            }
            var filtered = LiftAudioPolicy.FilterTracks(rawVoices, null);
            var seenVoices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in filtered)
            {
                string name = ((string)v["name"] ?? "").Trim();
                if (!string.IsNullOrEmpty(name) && seenVoices.Add(name))
                {
                    voices.Add(name);
                    if (voices.Count >= 14) break;
                }
            }
        }
        catch { }
        var existing = Get(item, allowStale: true);
        int prevQ = (int?)existing?["max_quality_height"] ?? 0;
        return new JObject
        {
            ["item"] = item,
            ["movie"] = movie,
            ["title"] = (string)playlist["title"] ?? "",
            ["seasons"] = seasons,
            ["voices"] = voices,
            ["has_vp9"] = hasVp9,
            ["has_hls"] = hasHls,
            ["max_quality_height"] = prevQ,
            ["_av"] = 2,
            ["at"] = HomeDb.Now()
        };
    }

    public static bool RecordQualityHeight(long item, int rawMaxHeight)
    {
        if (item <= 0 || rawMaxHeight <= 0) return false;
        var meta = Get(item, allowStale: true);
        if (meta == null) return false;
        int prev = (int?)meta["max_quality_height"] ?? 0;
        if (rawMaxHeight <= prev) return false;
        var updated = (JObject)meta.DeepClone();
        updated["max_quality_height"] = rawMaxHeight;
        long at = (long?)updated["at"] ?? HomeDb.Now();
        Ram[item] = (at, updated);
        try { HomeDb.Set("lift_pl:" + item, updated.ToString(Formatting.None)); } catch { }
        return true;
    }

    public static void Put(long item, JObject playlist)
    {
        if (item <= 0 || playlist == null) return;
        var meta = ExtractMeta(item, playlist);
        long now = HomeDb.Now();
        Ram[item] = (now, meta);
        try { HomeDb.Set("lift_pl:" + item, meta.ToString(Formatting.None)); } catch { }
    }

    public static JObject Get(long item, bool allowStale = false)
    {
        if (item <= 0) return null;
        long now = HomeDb.Now();
        if (Ram.TryGetValue(item, out var e) && (allowStale || (now - e.at < TtlMs && (int?)e.meta?["_av"] == 2)))
            return e.meta;
        try
        {
            string raw = HomeDb.Get("lift_pl:" + item);
            if (!string.IsNullOrEmpty(raw))
            {
                var meta = JObject.Parse(raw);
                long at = (long?)meta["at"] ?? 0;
                if (allowStale || (now - at < TtlMs && (int?)meta["_av"] == 2))
                {
                    Ram[item] = (at, meta);
                    return meta;
                }
            }
        }
        catch { }
        return null;
    }

    public static async Task<JObject> GetOrFetchAsync(LiftApiClient client, long item, CancellationToken ct)
    {
        var cached = Get(item, allowStale: false);
        if (cached != null) return cached;
        var pl = await client.Playlist(item, ct);
        Put(item, pl);
        return Get(item, allowStale: true) ?? ExtractMeta(item, pl);
    }

    public static HashSet<(int s, int e)> EpisodeSet(long item)
    {
        var meta = Get(item, allowStale: true);
        var set = new HashSet<(int s, int e)>();
        if (meta?["seasons"] is not JArray seasons) return set;
        foreach (var s in seasons.Children<JObject>())
        {
            int sn = (int?)s["season"] ?? 0;
            if (sn < 0 || s["episodes"] is not JArray eps) continue;
            foreach (var e in eps.Children<JObject>())
            {
                int en = (int?)e["episode"] ?? 0;
                if (en > 0) set.Add((sn, en));
            }
        }
        return set;
    }

    public static void TryScheduleRefresh(LiftApiClient client, long item)
    {
        if (client == null || item <= 0) return;
        if (RefreshInFlight.ContainsKey(item)) return;
        long now = HomeDb.Now();
        if (RefreshCooldown.TryGetValue(item, out var cd) && now - cd.at < cd.cooldownMs) return;
        if (!RefreshGate.Wait(0)) return;
        if (!RefreshInFlight.TryAdd(item, 0))
        {
            RefreshGate.Release();
            return;
        }
        if (RefreshCooldown.Count > 512)
        {
            foreach (var k in RefreshCooldown.Keys.Take(128).ToList()) RefreshCooldown.TryRemove(k, out _);
        }
        int prevCount = cd.lastCount > 0 ? cd.lastCount : EpisodeSet(item).Count;
        long curCooldown = cd.cooldownMs >= BaseRefreshCooldownMs ? cd.cooldownMs : BaseRefreshCooldownMs;
        RefreshCooldown[item] = (now, curCooldown, prevCount);
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                var pl = await client.Playlist(item, cts.Token);
                Put(item, pl);
                int nextCount = EpisodeSet(item).Count;
                long nextCd = nextCount == prevCount
                    ? Math.Min(MaxRefreshCooldownMs, curCooldown * 2)
                    : BaseRefreshCooldownMs;
                RefreshCooldown[item] = (HomeDb.Now(), nextCd, nextCount);
            }
            catch { }
            finally
            {
                RefreshInFlight.TryRemove(item, out _);
                RefreshGate.Release();
            }
        });
    }
}

public static class LiftMatcher
{
    const long MatchedTtlMs = 30L * 24 * 3600_000;
    const long NotFoundRecentTtlMs = 6L * 3600_000;
    const long NotFoundOldTtlMs = 72L * 3600_000;

    static readonly SemaphoreSlim Gate = new(3, 3);
    static readonly ConcurrentDictionary<string, Task<JObject>> InFlight = new(StringComparer.Ordinal);
    static readonly Regex ReYearSuffix = new(@"\s*\(\d{4}\)\s*$", RegexOptions.Compiled);
    static readonly Regex ReSubtitle = new(@"[:(\-–—].*$", RegexOptions.Compiled);
    static readonly Regex ReSequel = new(@"(?i)\b(2|3|4|5|ii|iii|iv|part|часть|special|ova|oav)\b", RegexOptions.Compiled);

    public static string Norm(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.ToLowerInvariant().Replace('ё', 'е').Replace('э', 'е').Replace("&", " and ");
        var sb = new StringBuilder(s.Length);
        bool space = false;
        foreach (char ch in s)
        {
            if (char.IsLetterOrDigit(ch)) { sb.Append(ch); space = false; }
            else if (!space && sb.Length > 0) { sb.Append(' '); space = true; }
        }
        return sb.ToString().Trim();
    }

    static double DiceSimilarity(string a, string b)
    {
        if (a == b) return a.Length > 0 ? 1.0 : 0.0;
        if (a.Length < 2 || b.Length < 2) return 0.0;
        var bigramsA = new HashSet<string>();
        for (int i = 0; i < a.Length - 1; i++) bigramsA.Add(a.Substring(i, 2));
        int hits = 0, totalB = b.Length - 1;
        var seenB = new HashSet<string>();
        for (int i = 0; i < b.Length - 1; i++)
        {
            string bg = b.Substring(i, 2);
            if (seenB.Add(bg) && bigramsA.Contains(bg)) hits++;
        }
        return (2.0 * hits) / (bigramsA.Count + totalB);
    }

    static bool IsMovieType(int t) => t is 1 or 2 or 6;
    static bool IsSeriesType(int t) => t is 3 or 7;

    static int ParseYear(string s) => !string.IsNullOrEmpty(s) && s.Length >= 4 && int.TryParse(s[..4], out int y) ? y : 0;

    public static int ScoreCandidate(IReadOnlyList<string> tmdbTitles, int tmdbYear, string media, JObject cand)
    {
        int type = (int?)cand["type"] ?? 0;
        if (media == "movie" && IsSeriesType(type)) return -1;
        if (media == "tv" && IsMovieType(type)) return -1;

        int candYear = (int?)cand["year"] ?? 0;
        int yearDiff = (tmdbYear > 0 && candYear > 0) ? Math.Abs(tmdbYear - candYear) : 0;
        if (tmdbYear > 0 && candYear > 0 && yearDiff >= 2) return -1;

        int score = 0;
        if (media == "movie" && IsMovieType(type)) score += 15;
        else if (media == "tv" && IsSeriesType(type)) score += 15;

        if (tmdbYear > 0 && candYear > 0) score += yearDiff == 0 ? 25 : 10;

        string cRu = Norm((string)cand["name"] ?? "");
        string cOrig = Norm((string)cand["origin_name"] ?? "");
        var candTitles = new[] { cRu, cOrig }.Where(x => x.Length > 0).Distinct().ToList();
        var normTmdb = tmdbTitles.Select(Norm).Where(x => x.Length > 0).Distinct().ToList();

        int titleScore = 0;
        bool bothExact = normTmdb.Count >= 2 && cRu.Length > 0 && cOrig.Length > 0
            && normTmdb.Contains(cRu) && normTmdb.Contains(cOrig);
        if (bothExact) titleScore = 60;
        else
        {
            foreach (var tt in normTmdb)
            foreach (var ct in candTitles)
            {
                if (tt == ct && tt.Length >= 3) { titleScore = Math.Max(titleScore, 52); continue; }
                string ttSub = Norm(ReSubtitle.Replace(tt, ""));
                string ctSub = Norm(ReSubtitle.Replace(ct, ""));
                if (ttSub.Length >= 4 && ttSub == ctSub) { titleScore = Math.Max(titleScore, 42); continue; }
                double sim = DiceSimilarity(tt, ct);
                if (sim >= 0.85) titleScore = Math.Max(titleScore, (int)Math.Round(32 + (sim - 0.85) * 53));
            }
        }
        score += titleScore;

        // Sequel/edition mismatch guard.
        var tmdbSeq = new HashSet<string>(tmdbTitles.SelectMany(t => ReSequel.Matches(t).Select(m => m.Value.ToLowerInvariant())));
        var candSeq = new HashSet<string>(new[] { (string)cand["name"] ?? "", (string)cand["origin_name"] ?? "" }
            .SelectMany(t => ReSequel.Matches(t).Select(m => m.Value.ToLowerInvariant())));
        if (!tmdbSeq.SetEquals(candSeq)) score -= 25;

        return score;
    }

    public static async Task<JObject> EnsureMatchedAsync(LiftApiClient client, string media, long tmdb, CancellationToken ct)
    {
        var existing = LiftBindings.GetTitle(media, tmdb);
        long now = HomeDb.Now();
        if (existing != null)
        {
            long? exp = (long?)existing["expires_at"];
            if (!exp.HasValue || now < exp.Value) return existing;
        }
        string key = $"{media}:{tmdb}";
        var task = InFlight.GetOrAdd(key, _ => MatchCoreAsync(client, media, tmdb, key));
        return await task.WaitAsync(ct);
    }

    static async Task<JObject> MatchCoreAsync(LiftApiClient client, string media, long tmdb, string key)
    {
        await Task.Yield();
        using var innerCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = innerCts.Token;
        bool entered = false;
        try
        {
            await Gate.WaitAsync(ct);
            entered = true;
            var card = await KpMap.TmdbCard(media, tmdb);
            if (card == null) throw new InvalidDataException("lift_tmdb_missing");

            string ruTitle = ReYearSuffix.Replace((string)(media == "tv" ? card["name"] : card["title"]) ?? "", "").Trim();
            string origTitle = ReYearSuffix.Replace((string)(media == "tv" ? card["original_name"] : card["original_title"]) ?? "", "").Trim();
            int tmdbYear = ParseYear((string)(media == "tv" ? card["first_air_date"] : card["release_date"]));

            var queries = new List<string>();
            if (!string.IsNullOrWhiteSpace(ruTitle)) queries.Add(ruTitle);
            if (!string.IsNullOrWhiteSpace(origTitle) && !string.Equals(origTitle, ruTitle, StringComparison.OrdinalIgnoreCase))
                queries.Add(origTitle);

            var titlesForScore = new List<string>(queries);
            var pool = new Dictionary<long, JObject>();
            int bestScore = -1;

            foreach (var q in queries)
            {
                var res = await client.Search(q, ct);
                foreach (var it in (res["items"] as JArray ?? new JArray()).Children<JObject>())
                {
                    long id = (long?)it["id"] ?? 0;
                    if (id > 0 && !pool.ContainsKey(id)) pool[id] = it;
                }
            }

            List<(JObject cand, int score)> Rank() => pool.Values
                .Select(c => (cand: c, score: ScoreCandidate(titlesForScore, tmdbYear, media, c)))
                .Where(x => x.score >= 0)
                .OrderByDescending(x => x.score)
                .ThenBy(x => Math.Abs(((int?)x.cand["year"] ?? 0) - tmdbYear))
                .ToList();

            var ranked = Rank();
            bestScore = ranked.Count > 0 ? ranked[0].score : -1;

            if (bestScore < 75)
            {
                try
                {
                    var enCard = await KpMap.TmdbRaw($"{media}/{tmdb}?language=en-US");
                    string enTitle = ReYearSuffix.Replace((string)(media == "tv" ? enCard?["name"] : enCard?["title"]) ?? "", "").Trim();
                    if (!string.IsNullOrWhiteSpace(enTitle) && !titlesForScore.Contains(enTitle, StringComparer.OrdinalIgnoreCase))
                    {
                        titlesForScore.Add(enTitle);
                        var res = await client.Search(enTitle, ct);
                        foreach (var it in (res["items"] as JArray ?? new JArray()).Children<JObject>())
                        {
                            long id = (long?)it["id"] ?? 0;
                            if (id > 0 && !pool.ContainsKey(id)) pool[id] = it;
                        }
                        ranked = Rank();
                        bestScore = ranked.Count > 0 ? ranked[0].score : -1;
                    }
                }
                catch { }
            }

            var top5 = new JArray(ranked.Take(5).Select(x => new JObject
            {
                ["id"] = x.cand["id"],
                ["name"] = x.cand["name"],
                ["origin_name"] = x.cand["origin_name"],
                ["year"] = x.cand["year"],
                ["type"] = x.cand["type"],
                ["score"] = x.score
            }));

            long now = HomeDb.Now();
            bool clearWinner = ranked.Count > 0 && ranked[0].score >= 70
                && (ranked.Count == 1 || ranked[0].score - ranked[1].score >= 10);

            if (clearWinner)
            {
                long itemId = (long)ranked[0].cand["id"];
                var pl = await client.Playlist(itemId, ct);
                bool validKind = media == "movie"
                    ? pl["streams"] is JObject
                    : (pl["seasons"] as JArray)?.Count > 0;
                if (validKind)
                {
                    LiftPlaylistCache.Put(itemId, pl);
                    var mapping = new JObject
                    {
                        ["status"] = "matched",
                        ["mode"] = "auto",
                        ["item"] = itemId,
                        ["movie"] = media == "movie",
                        ["name"] = ranked[0].cand["name"],
                        ["origin_name"] = ranked[0].cand["origin_name"],
                        ["year"] = ranked[0].cand["year"],
                        ["type"] = ranked[0].cand["type"],
                        ["quality"] = (string)ranked[0].cand["quality"] ?? "",
                        ["score"] = ranked[0].score,
                        ["candidates"] = top5,
                        ["matched_at"] = now,
                        ["expires_at"] = now + MatchedTtlMs,
                        ["approved_by"] = Profiles.CurrentId ?? "auto",
                        ["revision"] = Guid.NewGuid().ToString("N"),
                        ["edition"] = Guid.NewGuid().ToString("N")
                    };
                    return LiftBindings.PutTitle(media, tmdb, mapping);
                }
            }

            bool isRecent = tmdbYear >= DateTime.UtcNow.Year - 1;
            var notFound = new JObject
            {
                ["status"] = "not_found",
                ["mode"] = "auto",
                ["item"] = 0,
                ["candidates"] = top5,
                ["matched_at"] = now,
                ["expires_at"] = now + (isRecent ? NotFoundRecentTtlMs : NotFoundOldTtlMs)
            };
            return LiftBindings.PutTitle(media, tmdb, notFound);
        }
        finally
        {
            if (entered) Gate.Release();
            InFlight.TryRemove(key, out _);
        }
    }

    static readonly ConcurrentDictionary<string, byte> BgMatchInFlight = new();
    static readonly ConcurrentDictionary<string, long> BgMatchCooldown = new();
    static readonly SemaphoreSlim BgMatchGate = new(2, 2);

    public static void TryScheduleMatch(LiftApiClient client, string media, long tmdb)
    {
        if (client == null || tmdb <= 0 || media is not ("movie" or "tv")) return;
        string key = $"{media}:{tmdb}";
        if (BgMatchInFlight.ContainsKey(key)) return;
        long now = HomeDb.Now();
        if (BgMatchCooldown.TryGetValue(key, out long until) && now < until) return;
        if (!BgMatchGate.Wait(0)) return;
        if (!BgMatchInFlight.TryAdd(key, 0))
        {
            BgMatchGate.Release();
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(6000);
                var b = await EnsureMatchedAsync(client, media, tmdb, cts.Token);
                long item = (string)b?["status"] == "matched" ? ((long?)b["item"] ?? 0) : 0;
                if (item > 0 && LiftPlaylistCache.Get(item, allowStale: false) == null)
                    await LiftPlaylistCache.GetOrFetchAsync(client, item, cts.Token);
                BgMatchCooldown[key] = HomeDb.Now() + 30 * 60_000;
            }
            catch
            {
                BgMatchCooldown[key] = HomeDb.Now() + 10 * 60_000;
            }
            finally
            {
                BgMatchInFlight.TryRemove(key, out _);
                BgMatchGate.Release();
            }
        });
    }

    public static string SafeHttpsImg(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)) return "";
        if (uri.HostNameType == UriHostNameType.IPv4 || uri.HostNameType == UriHostNameType.IPv6) return "";
        string h = uri.Host.ToLowerInvariant();
        if (h == "localhost" || h.EndsWith(".local", StringComparison.Ordinal) || h.EndsWith(".internal", StringComparison.Ordinal)) return "";
        return uri.GetLeftPart(UriPartial.Path);
    }

    public static JObject LiftOnlyCard(JObject rawItem, string media)
    {
        long id = (long?)rawItem?["id"] ?? 0;
        string name = ((string)rawItem?["name"] ?? "").Trim();
        if (id <= 0 || string.IsNullOrEmpty(name)) return null;
        string orig = ((string)rawItem["origin_name"] ?? "").Trim();
        int year = (int?)rawItem["year"] ?? 0;
        string date = year > 1880 && year < 2100 ? $"{year}-01-01" : "";
        string img = SafeHttpsImg((string)rawItem["poster"]);
        string qRaw = ((string)rawItem["quality"] ?? "").Trim().ToUpperInvariant();
        string qLabel = qRaw.Contains("4K") || qRaw.Contains("2160") ? "4K"
            : qRaw.Contains("FHD") || qRaw.Contains("1080") ? "1080p"
            : qRaw.Contains("HD") || qRaw.Contains("720") ? "720p" : "";
        var card = new JObject
        {
            ["id"] = "lf_" + id,
            ["lift_only"] = true,
            ["lift_id"] = id,
            ["lf_has"] = true,
            ["source"] = "lift",
            ["media_type"] = media,
            ["img"] = img
        };
        if (media == "tv")
        {
            card["name"] = name;
            if (!string.IsNullOrEmpty(orig)) card["original_name"] = orig;
            if (!string.IsNullOrEmpty(date)) card["first_air_date"] = date;
            if (!string.IsNullOrEmpty(qLabel)) card["cp_quality"] = qLabel;
        }
        else
        {
            card["title"] = name;
            if (!string.IsNullOrEmpty(orig)) card["original_title"] = orig;
            if (!string.IsNullOrEmpty(date)) card["release_date"] = date;
            if (!string.IsNullOrEmpty(qLabel)) card["release_quality"] = qLabel;
        }
        return card;
    }
}
