using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class CatalogRegistry
{
    public static readonly string[] BaseFeeds = { "new_movie", "new_serial", "new_cartoon", "new_cartoon_series", "anime", "ru_movie", "ru_serial" };
    public const int DefaultMaxCards = 8000;
    public const int MaxPagesPerFeed = 25; // up to ~500 ranks per base feed (kept lean & fast)

    public static bool IsEnabled => HomeDb.Get("catalog_db_v1") != "0";

    static readonly SemaphoreSlim refreshGate = new(1, 1);
    static readonly ConcurrentDictionary<string, long> seenBuffer = new();
    static Timer refreshTimer, enrichTimer, seenTimer;
    static int refreshing, enriching;
    static long tpBackoffUntil;
    static string lastRefreshError = "";
    static long lastRefreshAt;

    public static void EnsureSchema(SqliteConnection c)
    {
        HomeDb.Exec(c, @"CREATE TABLE IF NOT EXISTS catalog_cards (
            media TEXT NOT NULL,
            tmdb INTEGER NOT NULL,
            title TEXT NOT NULL DEFAULT '',
            orig_title TEXT NOT NULL DEFAULT '',
            year INTEGER NOT NULL DEFAULT 0,
            release_date TEXT NOT NULL DEFAULT '',
            vote_average REAL NOT NULL DEFAULT 0,
            vote_count INTEGER NOT NULL DEFAULT 0,
            popularity REAL NOT NULL DEFAULT 0,
            orig_lang TEXT NOT NULL DEFAULT '',
            kind TEXT NOT NULL DEFAULT '',
            card_json TEXT NOT NULL,
            updated_at INTEGER NOT NULL,
            last_seen_at INTEGER NOT NULL,
            PRIMARY KEY (media, tmdb)
        );
        CREATE INDEX IF NOT EXISTS ix_cc_seen ON catalog_cards(last_seen_at);
        CREATE INDEX IF NOT EXISTS ix_cc_rel_vote ON catalog_cards(release_date, vote_average);

        CREATE TABLE IF NOT EXISTS catalog_signals (
            media TEXT NOT NULL,
            tmdb INTEGER NOT NULL,
            tor_has_ru INTEGER,
            tor_sdr_mask INTEGER NOT NULL DEFAULT 0,
            tor_hdr_mask INTEGER NOT NULL DEFAULT 0,
            tor_noncam_mask INTEGER NOT NULL DEFAULT 0,
            tor_best_type TEXT NOT NULL DEFAULT '',
            tor_checked_at INTEGER NOT NULL DEFAULT 0,
            tp_status INTEGER,
            tp_height_mask INTEGER NOT NULL DEFAULT 0,
            tp_has_ru INTEGER NOT NULL DEFAULT 0,
            tp_checked_at INTEGER NOT NULL DEFAULT 0,
            kp_id INTEGER,
            kp_checked_at INTEGER NOT NULL DEFAULT 0,
            lf_item INTEGER,
            lf_checked_at INTEGER NOT NULL DEFAULT 0,
            an_has INTEGER,
            an_checked_at INTEGER NOT NULL DEFAULT 0,
            updated_at INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (media, tmdb)
        );
        CREATE INDEX IF NOT EXISTS ix_cs_tp_checked ON catalog_signals(tp_checked_at);

        CREATE TABLE IF NOT EXISTS catalog_feed_items (
            feed_key TEXT NOT NULL,
            rank INTEGER NOT NULL,
            media TEXT NOT NULL,
            tmdb INTEGER NOT NULL,
            feed_score REAL NOT NULL DEFAULT 0,
            updated_at INTEGER NOT NULL,
            PRIMARY KEY (feed_key, rank),
            UNIQUE (feed_key, media, tmdb)
        );
        CREATE INDEX IF NOT EXISTS ix_cfi_card ON catalog_feed_items(media, tmdb);

        CREATE TABLE IF NOT EXISTS catalog_feed_meta (
            feed_key TEXT PRIMARY KEY,
            built_at INTEGER NOT NULL DEFAULT 0,
            feed_rev INTEGER NOT NULL DEFAULT 0,
            total_items INTEGER NOT NULL DEFAULT 0,
            next_tmdb_page INTEGER NOT NULL DEFAULT 1,
            status TEXT NOT NULL DEFAULT 'empty',
            last_error TEXT NOT NULL DEFAULT ''
        );");
    }

    public static int HeightMask(int height)
    {
        if (height >= 2160) return 16;
        if (height >= 1440) return 8;
        if (height >= 1080) return 4;
        if (height >= 720) return 2;
        if (height > 0) return 1;
        return 0;
    }

    public static bool MaskFitsCap(int mask, int maxHeight, int minHeight = -1)
    {
        if (mask <= 0) return false;
        int minH = minHeight < 0 ? TorrentQuality.MinQualityHeight() : minHeight;
        if (minH >= 1080)
        {
            if (maxHeight <= 0 || maxHeight >= 2160) return (mask & (4 | 8 | 16)) != 0;
            if (maxHeight >= 1440) return (mask & (4 | 8)) != 0;
            if (maxHeight >= 1080) return (mask & 4) != 0;
            return false;
        }
        if (maxHeight <= 0 || maxHeight >= 2160) return true;
        int allowed = 0;
        if (maxHeight >= 1440) allowed = 1 | 2 | 4 | 8;
        else if (maxHeight >= 1080) allowed = 1 | 2 | 4;
        else if (maxHeight >= 720) allowed = 1 | 2;
        else allowed = 1;
        return (mask & allowed) != 0;
    }

    public static void Start()
    {
        if (Profiles.IsTest) return;
        _ = Task.Run(() =>
        {
            try { BootstrapFromLegacy(); } catch { }
        });
        refreshTimer ??= new Timer(_ => _ = RefreshAllAsync(force: false), null, TimeSpan.FromMinutes(3), TimeSpan.FromHours(3));
        enrichTimer ??= new Timer(_ => _ = EnrichTickAsync(), null, TimeSpan.FromSeconds(45), TimeSpan.FromSeconds(90));
        seenTimer ??= new Timer(_ => FlushSeen(), null, TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(3));
    }

    public static void Stop()
    {
        refreshTimer?.Dispose(); refreshTimer = null;
        enrichTimer?.Dispose(); enrichTimer = null;
        seenTimer?.Dispose(); seenTimer = null;
        FlushSeen();
    }

    public static void TouchSeen(string media, long tmdb)
    {
        if (tmdb <= 0) return;
        seenBuffer[$"{media}:{tmdb}"] = HomeDb.Now();
    }

    static void FlushSeen()
    {
        if (seenBuffer.IsEmpty) return;
        var batch = new List<(string m, long t, long at)>();
        foreach (var kv in seenBuffer.ToArray())
        {
            if (batch.Count >= 500) break;
            if (seenBuffer.TryRemove(kv.Key, out long at))
            {
                var p = kv.Key.Split(':');
                if (p.Length == 2 && long.TryParse(p[1], out long tid))
                    batch.Add((p[0], tid, at));
            }
        }
        if (batch.Count == 0) return;
        try
        {
            HomeDb.With(c =>
            {
                using var tx = c.BeginTransaction();
                foreach (var (m, t, at) in batch)
                    HomeDb.Exec(c, "UPDATE catalog_cards SET last_seen_at=@at WHERE media=@m AND tmdb=@t", ("@at", at), ("@m", m), ("@t", t));
                tx.Commit();
            });
        }
        catch { }
    }

    public static void UpsertTorrentSignal(string media, long tmdb, bool hasRu)
    {
        if ((media != "movie" && media != "tv") || tmdb <= 0) return;
        long now = HomeDb.Now();
        try
        {
            HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO catalog_signals(media,tmdb,tor_has_ru,tor_checked_at,updated_at)
                VALUES(@m,@t,@ok,@now,@now)
                ON CONFLICT(media,tmdb) DO UPDATE SET tor_has_ru=excluded.tor_has_ru, tor_checked_at=excluded.tor_checked_at, updated_at=excluded.updated_at",
                ("@m", media), ("@t", tmdb), ("@ok", hasRu ? 1 : 0), ("@now", now)));
        }
        catch { }
    }

    public static void UpsertTeamPlaySignal(string media, long tmdb, int status, int heightMask, bool hasRu = true)
    {
        if ((media != "movie" && media != "tv") || tmdb <= 0) return;
        long now = HomeDb.Now();
        try
        {
            HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO catalog_signals(media,tmdb,tp_status,tp_height_mask,tp_has_ru,tp_checked_at,updated_at)
                VALUES(@m,@t,@st,@hm,@ru,@now,@now)
                ON CONFLICT(media,tmdb) DO UPDATE SET
                  tp_status=excluded.tp_status,
                  tp_height_mask=CASE WHEN excluded.tp_height_mask>0 THEN excluded.tp_height_mask ELSE catalog_signals.tp_height_mask END,
                  tp_has_ru=CASE WHEN excluded.tp_status=1 THEN excluded.tp_has_ru ELSE catalog_signals.tp_has_ru END,
                  tp_checked_at=excluded.tp_checked_at,
                  updated_at=excluded.updated_at",
                ("@m", media), ("@t", tmdb), ("@st", status), ("@hm", heightMask), ("@ru", hasRu ? 1 : 0), ("@now", now)));
        }
        catch { }
    }

    public static void BootstrapFromLegacy()
    {
        if (HomeDb.Get("catalog_db_bootstrapped_v1") == "1") return;
        long now = HomeDb.Now();
        try
        {
            HomeDb.With(c =>
            {
                using var tx = c.BeginTransaction();
                // Import already resolved TeamPlay catalog rows
                var tpRows = HomeDb.Query(c, "SELECT media, tmdb, variants_json, seasons_json, entitled FROM tp_catalog");
                foreach (var r in tpRows)
                {
                    string m = r[0] as string ?? "";
                    long t = Convert.ToInt64(r[1]);
                    bool ent = Convert.ToInt64(r[4]) != 0;
                    var vars = TeamPlayStore.ParseVariants(r[2] as string);
                    int mask = 0;
                    foreach (var v in vars) mask |= HeightMask(v.Height);
                    if (m == "tv" && mask == 0) mask = HeightMask(1080);
                    bool resolved = (m == "movie" && vars.Count > 0) || (m == "tv" && ((r[3] as string) ?? "[]") != "[]");
                    if (!ent || resolved)
                    {
                        HomeDb.Exec(c, @"INSERT INTO catalog_signals(media,tmdb,tp_status,tp_height_mask,tp_has_ru,tp_checked_at,updated_at)
                            VALUES(@m,@t,@st,@hm,1,@now,@now)
                            ON CONFLICT(media,tmdb) DO UPDATE SET tp_status=excluded.tp_status, tp_height_mask=MAX(catalog_signals.tp_height_mask, excluded.tp_height_mask), tp_checked_at=excluded.tp_checked_at, updated_at=excluded.updated_at",
                            ("@m", m), ("@t", t), ("@st", ent ? 1 : 0), ("@hm", mask), ("@now", now));
                    }
                }
                tx.Commit();
            });
            HomeDb.Set("catalog_db_bootstrapped_v1", "1");
        }
        catch { }
    }

    public static async Task<JObject> RefreshAllAsync(bool force = false, CancellationToken ct = default)
    {
        if (!IsEnabled && !force) return Status();
        if (!await refreshGate.WaitAsync(0, ct)) return Status();
        Interlocked.Exchange(ref refreshing, 1);
        lastRefreshError = "";
        try
        {
            foreach (var feed in BaseFeeds)
            {
                if (ct.IsCancellationRequested) break;
                try { await RefreshFeedAsync(feed, ct); }
                catch (Exception ex)
                {
                    lastRefreshError = $"{feed}: {ex.Message}";
                    SetFeedError(feed, ex.Message);
                }
            }
            PruneOldCards(DefaultMaxCards);
            lastRefreshAt = HomeDb.Now();
        }
        finally
        {
            Interlocked.Exchange(ref refreshing, 0);
            refreshGate.Release();
        }
        return Status();
    }

    static void SetFeedError(string feed, string err)
    {
        try
        {
            HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO catalog_feed_meta(feed_key, built_at, feed_rev, total_items, next_tmdb_page, status, last_error)
                VALUES(@f, 0, 0, 0, 1, 'degraded', @e)
                ON CONFLICT(feed_key) DO UPDATE SET last_error=excluded.last_error, status=CASE WHEN catalog_feed_meta.total_items>0 THEN catalog_feed_meta.status ELSE 'degraded' END",
                ("@f", feed), ("@e", err.Length > 200 ? err.Substring(0, 200) : err)));
        }
        catch { }
    }

    static async Task RefreshFeedAsync(string feed, CancellationToken ct)
    {
        long now = HomeDb.Now();
        var collected = new List<(string media, long tmdb, JObject card, double score)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int nextPage = 1;
        int totalPages = 1;

        for (int p = 1; p <= MaxPagesPerFeed && collected.Count < 480; p++)
        {
            (JArray results, int pages) src;
            if (feed == "new_movie") src = await KpUnified.NewReleases("movie", p, null, requireSource: true);
            else if (feed == "new_serial") src = await KpUnified.NewReleases("tv", p, null, "no", requireSource: true);
            else if (feed == "new_cartoon") src = await KpUnified.CartoonList(p);
            else if (feed == "new_cartoon_series") src = await KpUnified.CartoonSeriesList(p);
            else if (feed == "anime") src = await KpUnified.AnimeList(p);
            else if (feed == "ru_movie") src = await KpUnified.RussianList("movie", p);
            else if (feed == "ru_serial") src = await KpUnified.RussianList("tv", p);
            else break;

            if (src.pages > totalPages) totalPages = src.pages;
            nextPage = p + 1;

            if (src.results != null)
            {
                foreach (var c in src.results.Children<JObject>())
                {
                    if (!long.TryParse(c["id"]?.ToString(), out long tid) || tid <= 0) continue;
                    string media = CardKind.Media(c);
                    if (media != "movie" && media != "tv") media = (feed == "new_movie" || feed == "new_cartoon" || feed == "ru_movie") ? "movie" : "tv";
                    if (!seen.Add($"{media}:{tid}")) continue;
                    double vote = (double?)c["vote_average"] ?? 0;
                    collected.Add((media, tid, c, vote));
                }
            }
            if (nextPage > totalPages) break;
            await Task.Delay(120, ct);
        }

        if (collected.Count == 0)
        {
            SetFeedError(feed, "empty_source");
            return;
        }

        // Write cards in batches (<= 150 per tx)
        for (int off = 0; off < collected.Count; off += 150)
        {
            var batch = collected.Skip(off).Take(150).ToList();
            HomeDb.With(c =>
            {
                using var tx = c.BeginTransaction();
                foreach (var (media, tid, card, vote) in batch)
                {
                    string title = (string)card["title"] ?? (string)card["name"] ?? "";
                    string orig = (string)card["original_title"] ?? (string)card["original_name"] ?? "";
                    string rel = (string)card["release_date"] ?? (string)card["first_air_date"] ?? "";
                    int year = rel.Length >= 4 && int.TryParse(rel.Substring(0, 4), out int y) ? y : 0;
                    double pop = (double?)card["popularity"] ?? 0;
                    int vc = (int?)card["vote_count"] ?? 0;
                    string lang = (string)card["original_language"] ?? "";
                    string kind = CardKind.Kind(card) ?? "";
                    HomeDb.Exec(c, @"INSERT INTO catalog_cards(media,tmdb,title,orig_title,year,release_date,vote_average,vote_count,popularity,orig_lang,kind,card_json,updated_at,last_seen_at)
                        VALUES(@m,@t,@ti,@or,@yr,@rd,@va,@vc,@po,@ol,@kd,@cj,@now,@now)
                        ON CONFLICT(media,tmdb) DO UPDATE SET
                          title=excluded.title, orig_title=excluded.orig_title, year=excluded.year,
                          release_date=excluded.release_date, vote_average=excluded.vote_average,
                          vote_count=excluded.vote_count, popularity=excluded.popularity,
                          orig_lang=excluded.orig_lang, kind=excluded.kind, card_json=excluded.card_json,
                          updated_at=excluded.updated_at",
                        ("@m", media), ("@t", tid), ("@ti", title), ("@or", orig), ("@yr", year),
                        ("@rd", rel), ("@va", vote), ("@vc", vc), ("@po", pop), ("@ol", lang),
                        ("@kd", kind), ("@cj", card.ToString(Formatting.None)), ("@now", now));
                }
                tx.Commit();
            });
        }

        // Atomic swap of catalog_feed_items
        HomeDb.With(c =>
        {
            using var tx = c.BeginTransaction();
            HomeDb.Exec(c, "DELETE FROM catalog_feed_items WHERE feed_key=@f", ("@f", feed));
            int rank = 1;
            foreach (var (media, tid, _, score) in collected)
            {
                HomeDb.Exec(c, "INSERT INTO catalog_feed_items(feed_key,rank,media,tmdb,feed_score,updated_at) VALUES(@f,@r,@m,@t,@sc,@now)",
                    ("@f", feed), ("@r", rank++), ("@m", media), ("@t", tid), ("@sc", score), ("@now", now));
            }
            HomeDb.Exec(c, @"INSERT INTO catalog_feed_meta(feed_key,built_at,feed_rev,total_items,next_tmdb_page,status,last_error)
                VALUES(@f,@now,1,@cnt,@np,'ready','')
                ON CONFLICT(feed_key) DO UPDATE SET built_at=excluded.built_at, feed_rev=catalog_feed_meta.feed_rev+1,
                  total_items=excluded.total_items, next_tmdb_page=excluded.next_tmdb_page, status='ready', last_error=''",
                ("@f", feed), ("@now", now), ("@cnt", collected.Count), ("@np", nextPage));
            tx.Commit();
        });
    }

    static async Task EnrichTickAsync()
    {
        if (!IsEnabled || !TeamPlayRuntime.IsEnabled || TeamPlayStore.LoadAuth() == null) return;
        long now = HomeDb.Now();
        if (Volatile.Read(ref tpBackoffUntil) > now) return;
        if (Interlocked.CompareExchange(ref enriching, 1, 0) != 0) return;
        try
        {
            // Priority P0: TV series in tp_catalog missing seasons_json (fixes TT+N!) + top-60 movie/tv feed cards missing tp_status
            var todo = HomeDb.With(c =>
            {
                var list = new List<(string m, long t)>();
                long scStale = now - 24L * 3600_000;
                var sRows = HomeDb.Query(c, "SELECT media, tmdb FROM tp_catalog WHERE media='tv' AND entitled=1 AND seasons_json='[]' AND seasons_checked_at < @sc ORDER BY seasons_checked_at ASC, updated_at DESC LIMIT 8", ("@sc", scStale));
                foreach (var r in sRows) list.Add((r[0] as string, Convert.ToInt64(r[1])));
                var fRows = HomeDb.Query(c, @"SELECT fi.media, fi.tmdb FROM catalog_feed_items fi
                    LEFT JOIN catalog_signals cs ON cs.media=fi.media AND cs.tmdb=fi.tmdb
                    WHERE fi.rank <= 80 AND (cs.tp_status IS NULL OR cs.tp_checked_at < @stale)
                    ORDER BY CASE WHEN cs.tp_status IS NULL THEN 0 ELSE 1 END, fi.rank ASC LIMIT 20",
                    ("@stale", now - 24L * 3600_000));
                foreach (var r in fRows)
                {
                    var key = (r[0] as string, Convert.ToInt64(r[1]));
                    if (!list.Contains(key)) list.Add(key);
                }
                return list;
            });

            foreach (var (m, tid) in todo.Take(25))
            {
                try
                {
                    if (m == "tv")
                    {
                        var d = await TeamPlayClient.FetchSeriesDetailsAsync(tid);
                        TeamPlayStore.TouchSeasonsChecked("tv", tid);
                        if (d != null)
                        {
                            var seasons = TeamPlayStore.CompactSeasons(d["seasons"] as JArray ?? new JArray());
                            TeamPlayStore.UpsertCatalog("tv", tid, $"tmdb-{tid}", (string)d["title"] ?? "", (string)d["original_title"] ?? "", (int?)d["year"] ?? 0, new JArray(), seasons);
                            UpsertTeamPlaySignal("tv", tid, seasons.Count > 0 ? 1 : 0, HeightMask(1080), true);
                        }
                        else UpsertTeamPlaySignal("tv", tid, 0, 0, false);
                    }
                    else
                    {
                        var d = await TeamPlayClient.FetchMovieDetailsAsync($"tmdb-{tid}");
                        var varsRaw = d?["variants"] as JArray;
                        if (varsRaw != null && varsRaw.Count > 0)
                        {
                            var normVars = new JArray();
                            int idx = 0, mask = 0;
                            foreach (var v in varsRaw.Children<JObject>())
                            {
                                string aid = (string)v["asset_id"] ?? "";
                                if (aid.Length == 0) continue;
                                int h = TeamPlayStore.ParseHeight((string)v["resolution"] ?? "");
                                mask |= HeightMask(h);
                                normVars.Add(new JObject
                                {
                                    ["asset_id"] = aid, ["height"] = h, ["label"] = (string)v["resolution"] ?? "",
                                    ["codec"] = (string)v["codec"] ?? "", ["duration_sec"] = (int?)v["duration_sec"] ?? 0,
                                    ["audio_languages"] = v["audio_languages"] ?? new JArray(), ["order_idx"] = idx++
                                });
                            }
                            string slug = (string)d["movie_id"];
                            if (string.IsNullOrWhiteSpace(slug)) slug = $"tmdb-{tid}";
                            TeamPlayStore.UpsertCatalog("movie", tid, slug, (string)d["title"] ?? "", (string)d["original_title"] ?? "", (int?)d["year"] ?? 0, normVars, new JArray());
                            UpsertTeamPlaySignal("movie", tid, 1, mask, true);
                        }
                        else UpsertTeamPlaySignal("movie", tid, 0, 0, false);
                    }
                }
                catch
                {
                    Volatile.Write(ref tpBackoffUntil, HomeDb.Now() + 15 * 60_000L);
                    break;
                }
                await Task.Delay(1200);
            }
        }
        finally { Interlocked.Exchange(ref enriching, 0); }
    }

    public static void PruneOldCards(int maxCards)
    {
        long now = HomeDb.Now();
        long cutoff = now - 30L * 86400_000L;
        long freshGuard = now - 86400_000L;
        try
        {
            HomeDb.With(c =>
            {
                // Always prune stale unreferenced cards (>30d)
                HomeDb.Exec(c, @"DELETE FROM catalog_cards WHERE (media, tmdb) IN (
                    SELECT cc.media, cc.tmdb FROM catalog_cards cc
                    LEFT JOIN catalog_feed_items fi ON fi.media=cc.media AND fi.tmdb=cc.tmdb
                    WHERE fi.tmdb IS NULL AND cc.last_seen_at < @cut)", ("@cut", cutoff));
                // Enforce hard cap (protecting anything seen in last 24h between tx)
                int total = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM catalog_cards")[0][0]);
                if (total > maxCards)
                {
                    int excess = total - maxCards;
                    HomeDb.Exec(c, @"DELETE FROM catalog_cards WHERE (media, tmdb) IN (
                        SELECT cc.media, cc.tmdb FROM catalog_cards cc
                        LEFT JOIN catalog_feed_items fi ON fi.media=cc.media AND fi.tmdb=cc.tmdb
                        WHERE fi.tmdb IS NULL AND cc.last_seen_at < @fg
                        ORDER BY cc.last_seen_at ASC LIMIT @lim)", ("@fg", freshGuard), ("@lim", excess));
                }
                // Always clean orphan signals + WAL maintenance (keep tp_movies_raw for unchanged movieUrl fallback)
                HomeDb.Exec(c, "DELETE FROM catalog_signals WHERE NOT EXISTS (SELECT 1 FROM catalog_cards cc WHERE cc.media=catalog_signals.media AND cc.tmdb=catalog_signals.tmdb)");
                HomeDb.Exec(c, "DELETE FROM tp_movies_raw WHERE updated_at < @rcut AND EXISTS (SELECT 1 FROM tp_catalog tc WHERE tc.media='movie' AND tc.slug=tp_movies_raw.slug)", ("@rcut", now - 30L * 86400_000L));
                try { HomeDb.Exec(c, "PRAGMA wal_checkpoint(PASSIVE);"); } catch { }
                try { HomeDb.Exec(c, "PRAGMA incremental_vacuum(200);"); } catch { }
                try { HomeDb.Exec(c, "PRAGMA optimize;"); } catch { }
            });
        }
        catch { }
    }

    public static async Task<(bool handled, JArray results, int pages, bool more)> TryReadPageAsync(string mode, int page, int months = 3, double minRate = 7.9, int maxHeight = 0)
    {
        if (!IsEnabled) return (false, null, 0, false);
        if (Profiles.Current?.Child == true) return (false, null, 0, false); // keep strict child catalog verification path intact
        if (page < 1) return (false, null, 0, false);

        if (!BaseFeeds.Contains(mode) && mode != "top_new")
            return (false, null, 0, false);

        // Check feed readiness
        if (mode != "top_new")
        {
            var meta = HomeDb.With(c => HomeDb.Query(c, "SELECT status, total_items FROM catalog_feed_meta WHERE feed_key=@f", ("@f", mode)));
            if (meta.Count == 0 || (meta[0][0] as string) != "ready" || Convert.ToInt32(meta[0][1]) == 0)
                return (false, null, 0, false);
        }
        else
        {
            int readyCnt = HomeDb.With(c => Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM catalog_feed_meta WHERE status='ready'")[0][0]));
            if (readyCnt == 0) return (false, null, 0, false);
        }

        const int pageSize = 20;
        int offset = (page - 1) * pageSize;
        var allRows = HomeDb.With(c =>
        {
            if (mode == "top_new")
            {
                string minDate = DateTime.UtcNow.AddMonths(-Math.Max(1, months)).ToString("yyyy-MM-dd");
                return HomeDb.Query(c, @"SELECT cc.media, cc.tmdb, cc.card_json, cs.tp_status, cs.tp_height_mask, cs.kp_id, cs.lf_item, cs.tor_has_ru, cs.an_has, cs.tor_checked_at
                    FROM catalog_cards cc
                    LEFT JOIN catalog_signals cs ON cs.media=cc.media AND cs.tmdb=cc.tmdb
                    WHERE cc.release_date >= @md AND cc.vote_average >= @mr
                    ORDER BY cc.vote_average DESC, cc.release_date DESC
                    LIMIT 500",
                    ("@md", minDate), ("@mr", minRate));
            }
            return HomeDb.Query(c, @"SELECT cc.media, cc.tmdb, cc.card_json, cs.tp_status, cs.tp_height_mask, cs.kp_id, cs.lf_item, cs.tor_has_ru, cs.an_has, cs.tor_checked_at
                FROM catalog_feed_items fi
                JOIN catalog_cards cc ON cc.media=fi.media AND cc.tmdb=fi.tmdb
                LEFT JOIN catalog_signals cs ON cs.media=fi.media AND cs.tmdb=fi.tmdb
                WHERE fi.feed_key=@f
                ORDER BY fi.rank ASC",
                ("@f", mode));
        });

        if (allRows.Count == 0) return (false, null, 0, false);

        string profileId = Profiles.CurrentId;
        string prof = KpStore.ResolveProfile(null);
        bool strict = Availability.StrictGlobal && mode != "top_new";
        bool tpEnabled = TeamPlayRuntime.IsEnabled && ProfilePolicy.SourceEnabled("teamplay");
        bool liftEnabled = HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabled("lift");

        var passed = new List<(string m, long tid, JObject card, int? tpSt, int tpMask, long kpId, long lfItem)>();
        int enqueued = 0;
        foreach (var r in allRows)
        {
            string m = r[0] as string ?? "movie";
            long tid = Convert.ToInt64(r[1]);
            JObject card;
            try { card = JObject.Parse(r[2] as string ?? "{}"); } catch { continue; }

            if (!Availability.HasRu(card)) continue;

            int? tpSt = (r[3] != null && r[3] is not DBNull) ? Convert.ToInt32(r[3]) : null;
            int tpMask = (r[4] != null && r[4] is not DBNull) ? Convert.ToInt32(r[4]) : 0;
            long kpId = (r[5] != null && r[5] is not DBNull) ? Convert.ToInt64(r[5]) : KpMap.CachedKp(m, tid);
            long lfItem = (r[6] != null && r[6] is not DBNull) ? Convert.ToInt64(r[6]) : 0;
            bool tpFits = tpEnabled && tpSt == 1 && (m == "tv" || MaskFitsCap(tpMask, maxHeight));
            bool anOk = (r[8] != null && r[8] is not DBNull && Convert.ToInt32(r[8]) == 1);

            bool? avOk = Availability.CachedOk(m, tid, profileId);
            if (avOk == null && r[7] != null && r[7] is not DBNull)
            {
                long torAt = (r[9] != null && r[9] is not DBNull) ? Convert.ToInt64(r[9]) : 0;
                if (HomeDb.Now() - torAt < 24L * 3600_000)
                    avOk = Convert.ToInt32(r[7]) == 1;
            }
            if (avOk == null && enqueued < 25)
            {
                Availability.EnqueueBackground(card, m, prof, profileId);
                enqueued++;
            }

            bool hasPlayable = avOk == true || kpId > 0 || (liftEnabled && lfItem > 0) || tpFits || anOk;
            if (strict && !hasPlayable) continue;
            if (!strict && avOk == false && !tpFits && kpId <= 0 && !(liftEnabled && lfItem > 0) && !anOk) continue;

            passed.Add((m, tid, card, tpSt, tpMask, kpId, lfItem));
        }

        if (passed.Count <= offset) return (false, null, 0, false); // fall through seamlessly to ProfileCatalogPages

        bool more = passed.Count > offset + pageSize;
        var slice = passed.Skip(offset).Take(pageSize).ToList();
        var tvIds = slice.Where(x => x.m == "tv").Select(x => x.tid).ToList();
        var tpMap = (tpEnabled && tvIds.Count > 0) ? TeamPlayStore.GetBatch(tvIds.Select(id => ("tv", id))) : new();
        var wsets = (tpEnabled && tvIds.Count > 0) ? await KpUnified.WatchedSets() : new();
        var resets = (tpEnabled && tvIds.Count > 0) ? await KpUnified.RecentResets() : new();

        var results = new JArray();
        foreach (var (m, tid, card, tpSt, tpMask, kpId, lfItem) in slice)
        {
            TouchSeen(m, tid);
            if (kpId > 0) card["kp_id"] = kpId;
            if (liftEnabled && lfItem > 0) card["lf_has"] = true;

            if (tpEnabled && tpSt.HasValue)
            {
                bool fits = tpSt.Value == 1 && (m == "tv" || MaskFitsCap(tpMask, maxHeight));
                card["tt_has"] = fits;
                if (fits && m == "tv" && tpMap.TryGetValue($"tv:{tid}", out var tpe))
                {
                    var eps = TeamPlayStore.EpisodeSet(tpe);
                    if (eps.Count > 0)
                    {
                        wsets.TryGetValue(tid, out var ws);
                        resets.TryGetValue(tid, out var rs);
                        var seen = ws != null ? new HashSet<(int, int)>(ws) : new HashSet<(int, int)>();
                        if (rs != null) seen.ExceptWith(rs);
                        int unseen = eps.Count(ep => !seen.Contains(ep));
                        if (unseen > 0) card["kp_new_tt"] = unseen;
                    }
                }
            }
            results.Add(card);
        }

        return (true, results, more ? page + 1 : page, more);
    }

    public static JObject Status()
    {
        return HomeDb.With(c =>
        {
            int cards = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM catalog_cards")[0][0]);
            int signals = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM catalog_signals")[0][0]);
            int tpOk = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM catalog_signals WHERE tp_status=1")[0][0]);
            var feeds = new JArray();
            foreach (var r in HomeDb.Query(c, "SELECT feed_key, built_at, feed_rev, total_items, next_tmdb_page, status, last_error FROM catalog_feed_meta ORDER BY feed_key"))
            {
                feeds.Add(new JObject
                {
                    ["feed"] = r[0] as string ?? "",
                    ["built_at"] = Convert.ToInt64(r[1]),
                    ["rev"] = Convert.ToInt32(r[2]),
                    ["items"] = Convert.ToInt32(r[3]),
                    ["next_page"] = Convert.ToInt32(r[4]),
                    ["status"] = r[5] as string ?? "",
                    ["last_error"] = r[6] as string ?? ""
                });
            }
            return new JObject
            {
                ["enabled"] = IsEnabled,
                ["refreshing"] = Volatile.Read(ref refreshing) != 0,
                ["enriching"] = Volatile.Read(ref enriching) != 0,
                ["last_refresh_at"] = lastRefreshAt,
                ["last_error"] = lastRefreshError,
                ["cards"] = cards,
                ["signals"] = signals,
                ["tp_matched"] = tpOk,
                ["feeds"] = feeds
            };
        });
    }
}

public class CatalogRegistryController : BaseController
{
    [HttpGet, AllowAnonymous, Route("themes.js")]
    public ActionResult ThemesJs()
    {
        Response.Headers["Cache-Control"] = "no-cache";
        string dir = string.IsNullOrEmpty(ModInit.modpath) ? "/opt/lampac/mods/HomeMedia" : ModInit.modpath;
        string p = Path.Combine(dir, "themes.js");
        string body = System.IO.File.Exists(p) ? System.IO.File.ReadAllText(p) : "";
        return Content(body, "application/javascript; charset=utf-8");
    }

    [HttpGet, AllowAnonymous, Route("home/admin/catalog")]
    public ActionResult GetStatus()
        => Profiles.Current?.Admin != true
            ? new ContentResult { Content = "{\"error\":\"admin_required\"}", ContentType = "application/json", StatusCode = 403 }
            : new ContentResult { Content = CatalogRegistry.Status().ToString(Formatting.None), ContentType = "application/json; charset=utf-8" };

    [HttpPost, AllowAnonymous, Route("home/admin/catalog/refresh")]
    public ActionResult TriggerRefresh()
    {
        if (Profiles.Current?.Admin != true)
            return new ContentResult { Content = "{\"error\":\"admin_required\"}", ContentType = "application/json", StatusCode = 403 };
        _ = Task.Run(() => CatalogRegistry.RefreshAllAsync(force: true));
        return new ContentResult { Content = "{\"ok\":true,\"started\":true}", ContentType = "application/json; charset=utf-8" };
    }
}
