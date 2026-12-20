using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class TeamPlayScanner
{
    static readonly SemaphoreSlim scanGate = new(1, 1);
    static readonly SemaphoreSlim voiceProbeGate = new(2, 2);
    static Timer timer;
    static string lastMovieHash = "", lastSeriesHash = "";
    static int running;
    static long hashesLoaded;

    static void EnsureHashesLoaded()
    {
        if (Interlocked.Exchange(ref hashesLoaded, 1) != 0) return;
        lastMovieHash = HomeDb.Get("tp_last_movie_hash") ?? "";
        lastSeriesHash = HomeDb.Get("tp_last_series_hash") ?? "";
    }

    public static void Start()
    {
        if (Profiles.IsTest) return;
        timer ??= new Timer(_ => _ = RunIfDueAsync(force: false), null, TimeSpan.FromMinutes(2), TimeSpan.FromHours(4));
    }

    public static void Stop() { timer?.Dispose(); timer = null; }

    public static JObject Status()
    {
        try
        {
            string raw = HomeDb.Get("tp_scan_status_v1");
            if (!string.IsNullOrEmpty(raw)) return JObject.Parse(raw);
        }
        catch { }
        return new JObject { ["at"] = 0, ["movies_synced"] = 0, ["series_synced"] = 0, ["errors"] = 0, ["last_error"] = "", ["backoff_until"] = 0, ["running"] = Volatile.Read(ref running) != 0 };
    }

    static void SaveStatus(long at, int movies, int series, int errors, string lastErr, long backoffUntil)
    {
        var obj = new JObject
        {
            ["at"] = at, ["movies_synced"] = movies, ["series_synced"] = series,
            ["errors"] = errors, ["last_error"] = lastErr ?? "", ["backoff_until"] = backoffUntil,
            ["running"] = Volatile.Read(ref running) != 0
        };
        HomeDb.Set("tp_scan_status_v1", obj.ToString(Formatting.None));
    }

    public static async Task<JObject> RunIfDueAsync(bool force = false, CancellationToken ct = default)
    {
        if (!TeamPlayRuntime.IsEnabled || TeamPlayStore.LoadAuth() == null)
            return Status();
        EnsureHashesLoaded();
        var cur = Status();
        long now = HomeDb.Now();
        long backoff = (long?)cur["backoff_until"] ?? 0;
        if (!force && backoff > now) return cur;
        if (!await scanGate.WaitAsync(0, ct)) return cur;
        Interlocked.Exchange(ref running, 1);
        int movies = 0, series = 0, errors = (int?)cur["errors"] ?? 0;
        string lastErr = "";
        try
        {
            await TeamPlayClient.FetchRuntimeVersionAsync(ct);
            var (movieUrl, seriesUrl) = await TeamPlayClient.FetchCatalogUrlsAsync(ct);
            if (!string.IsNullOrEmpty(movieUrl) && (force || movieUrl != lastMovieHash))
            {
                var doc = await TeamPlayClient.FetchCatalogDocumentAsync(movieUrl, ct);
                bool movieComplete = doc != null;
                for (int page = 0; doc != null && page < 20; page++)
                {
                    var cards = doc["cards"] as JArray;
                    if (cards != null && cards.Count > 0)
                    {
                        HomeDb.With(c =>
                        {
                            foreach (var card in cards.Children<JObject>())
                            {
                                string slug = (string)card["movie_id"] ?? "";
                                if (slug.Length == 0) continue;
                                HomeDb.Exec(c, @"INSERT INTO tp_movies_raw(slug,title,orig_title,year,asset_id,details_url,updated_at)
                                    VALUES(@s,@t,@o,@y,@a,@d,@now)
                                    ON CONFLICT(slug) DO UPDATE SET title=excluded.title,orig_title=excluded.orig_title,year=excluded.year,asset_id=excluded.asset_id,details_url=excluded.details_url,updated_at=excluded.updated_at",
                                    ("@s", slug), ("@t", (string)card["title"] ?? ""), ("@o", (string)card["original_title"] ?? ""),
                                    ("@y", (int?)card["year"] ?? 0), ("@a", (string)card["asset_id"] ?? (string)card["preferred_asset_id"] ?? ""),
                                    ("@d", (string)card["details_url"] ?? ""), ("@now", now));
                                movies++;
                            }
                        });
                    }
                    int? nextCursor = (int?)doc["next_cursor"];
                    if (!nextCursor.HasValue || nextCursor.Value <= 0 || cards == null || cards.Count == 0) break;
                    await Task.Delay(250, ct);
                    doc = await TeamPlayClient.FetchCatalogPageAsync("movie", nextCursor.Value, 150, ct);
                    if (doc == null) { movieComplete = false; break; }
                }
                if (movieComplete)
                {
                    lastMovieHash = movieUrl;
                    HomeDb.Set("tp_last_movie_hash", lastMovieHash);
                }
            }
            if (!string.IsNullOrEmpty(seriesUrl) && (force || seriesUrl != lastSeriesHash))
            {
                var doc = await TeamPlayClient.FetchCatalogDocumentAsync(seriesUrl, ct);
                bool seriesComplete = doc != null;
                for (int page = 0; doc != null && page < 20; page++)
                {
                    var cards = doc["cards"] as JArray;
                    if (cards != null && cards.Count > 0)
                    {
                        foreach (var card in cards.Children<JObject>())
                        {
                            string sk = (string)card["series_key"] ?? "";
                            if (!sk.StartsWith("tmdb-", StringComparison.OrdinalIgnoreCase) || !long.TryParse(sk.Substring(5), out long tid) || tid <= 0) continue;
                            TeamPlayStore.UpsertCatalog("tv", tid, sk, (string)card["title"] ?? "", (string)card["original_title"] ?? "", (int?)card["year"] ?? 0, new JArray(), new JArray(), seriesUrl);
                            series++;
                        }
                    }
                    int? nextCursor = (int?)doc["next_cursor"];
                    if (!nextCursor.HasValue || nextCursor.Value <= 0 || cards == null || cards.Count == 0) break;
                    await Task.Delay(250, ct);
                    doc = await TeamPlayClient.FetchCatalogPageAsync("series", nextCursor.Value, 150, ct);
                    if (doc == null) { seriesComplete = false; break; }
                }
                if (seriesComplete)
                {
                    lastSeriesHash = seriesUrl;
                    HomeDb.Set("tp_last_series_hash", lastSeriesHash);
                }
            }
            Interlocked.Exchange(ref running, 0);
            SaveStatus(now, movies, series, 0, "", 0);
        }
        catch (Exception ex)
        {
            errors++;
            lastErr = ex.Message;
            long waitMs = errors <= 1 ? 15 * 60_000L : errors == 2 ? 60 * 60_000L : 4 * 60 * 60_000L;
            Interlocked.Exchange(ref running, 0);
            SaveStatus(now, movies, series, errors, lastErr, now + waitMs);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
            scanGate.Release();
        }
        return Status();
    }

    public static async Task<TeamPlayStore.CatalogEntry> EnsureResolvedAsync(string media, long tmdb, CancellationToken ct = default)
    {
        if (!TeamPlayRuntime.IsEnabled || TeamPlayStore.LoadAuth() == null) return null;
        var cached = TeamPlayStore.Get(media, tmdb);
        if (cached != null && ((media == "movie" && cached.Variants.Count > 0) || (media == "tv" && cached.Seasons.Count > 0)))
            return cached;

        if (!await voiceProbeGate.WaitAsync(0, ct)) return cached;
        try
        {
            if (media == "tv")
            {
                var d = await TeamPlayClient.FetchSeriesDetailsAsync(tmdb, ct);
                if (d == null) return cached;
                var seasons = d["seasons"] as JArray ?? new JArray();
                TeamPlayStore.UpsertCatalog("tv", tmdb, $"tmdb-{tmdb}", (string)d["title"] ?? "", (string)d["original_title"] ?? "", (int?)d["year"] ?? 0, new JArray(), seasons);
                return TeamPlayStore.Get("tv", tmdb);
            }
            else
            {
                var card = await KpMap.TmdbCard("movie", tmdb);
                string title = (string)card?["title"] ?? "";
                string orig = (string)card?["original_title"] ?? "";
                string date = ((string)card?["release_date"] ?? "").Split('-')[0];
                int year = int.TryParse(date, out int y) ? y : 0;

                // Direct TMDB lookup works even when the movie is beyond the scanned catalog pages
                string slug = $"tmdb-{tmdb}";
                var d = await TeamPlayClient.FetchMovieDetailsAsync(slug, ct);
                if (d == null)
                {
                    var raw = TeamPlayStore.FindRawMovie(title, orig, year);
                    if (raw == null) return cached;
                    slug = raw.Value.slug;
                    d = await TeamPlayClient.FetchMovieDetailsAsync(slug, ct);
                }
                else
                {
                    string mid = (string)d["movie_id"];
                    if (!string.IsNullOrWhiteSpace(mid)) slug = mid;
                }
                var varsRaw = d?["variants"] as JArray;
                if (varsRaw == null || varsRaw.Count == 0) return cached;
                var normVars = new JArray();
                int idx = 0;
                foreach (var v in varsRaw.Children<JObject>())
                {
                    string aid = (string)v["asset_id"] ?? "";
                    if (aid.Length == 0) continue;
                    string res = (string)v["resolution"] ?? "";
                    normVars.Add(new JObject
                    {
                        ["asset_id"] = aid,
                        ["height"] = TeamPlayStore.ParseHeight(res),
                        ["label"] = res,
                        ["codec"] = (string)v["codec"] ?? "",
                        ["duration_sec"] = (int?)v["duration_sec"] ?? 0,
                        ["audio_languages"] = v["audio_languages"] ?? new JArray(),
                        ["order_idx"] = idx++
                    });
                }
                TeamPlayStore.UpsertCatalog("movie", tmdb, slug, (string)d?["title"] ?? title, (string)d?["original_title"] ?? orig, (int?)d?["year"] ?? year, normVars, new JArray());
                return TeamPlayStore.Get("movie", tmdb);
            }
        }
        catch { return cached; }
        finally { voiceProbeGate.Release(); }
    }
}
