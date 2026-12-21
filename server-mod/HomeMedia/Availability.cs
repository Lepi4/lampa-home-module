using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Фильтр «есть что смотреть по-русски» для списков новинок и аниме. Карточка остаётся, если
//   1) у названия есть кириллица (иероглифы и непереведённые названия убираем), и
//   2) тайтл есть в библиотеке Plex, либо в JacRed есть живая раздача с русской озвучкой, либо он есть на kino.pub (проверяется
//      последним и с лимитом)
//      (сиды > 0) с русской озвучкой. Если источник не ответил, это не считается отказом: карточку не прячем.
// Результат кэшируется (положительный дольше), проверка ограничена по времени: что не успели проверить, показываем
// как есть — при следующем открытии оно уже отфильтровано по кэшу.
public static class Availability
{
    static readonly string path = Path.Combine(Directory.GetCurrentDirectory(), "database", "availability_cache.json");
    static readonly ConcurrentDictionary<string, AEntry> cache = Load();
    static readonly SemaphoreSlim gate = new(12, 12);
    static readonly SemaphoreSlim bgGate = new(3, 3);
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(12) };
    static readonly object saveLock = new();
    static long clearEpoch;

    public static bool StrictGlobal => HomeDb.Get("availability_strict") != "0";
    static bool LiftEnabledFor(string profileId) => HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabledFor("lift", profileId);
    static bool TeamPlayEnabledFor(string profileId) => TeamPlayRuntime.IsEnabled && ProfilePolicy.SourceEnabledFor("teamplay", profileId);

    class AEntry { public bool ok; public long at; public bool final; public long asked; public int tries; public bool anime; public bool kp; public bool an; public string media; public string title; public string orig; public string date; }

    static readonly Regex reCyr = new("[А-Яа-яЁё]", RegexOptions.Compiled);
    static readonly Regex reCjk = new("[぀-ヿ㐀-鿿가-힯]", RegexOptions.Compiled);

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static bool Fresh(AEntry e) => Now - e.at < (e.ok ? 12 * 3600 : 3 * 3600);

    static readonly string[] CamBlock = { "TS" };
    static bool KpAvailable(string prof) => KpStore.HasToken(prof) || (KpBrowser.CaptureEnabled && (!KpBrowser.ManagedCapture || KpBrowser.HasAnyUsableSlot()));

    static string CacheKey(string media, long id, string profileId, bool noCam = false)
    {
        var p = Profiles.Get(profileId);
        long rev = (long?)p?["policy_rev"] ?? 0;
        return media + ":" + id + ":" + profileId + ":" + rev + (LiftEnabledFor(profileId) ? ":l1" : ":l0") + (TeamPlayEnabledFor(profileId) ? "_tp1" : "") + (noCam ? "_nc1" : "");
    }

    static ConcurrentDictionary<string, AEntry> Load()
    {
        try
        {
            if (File.Exists(path))
            {
                var d = JsonConvert.DeserializeObject<Dictionary<string, AEntry>>(File.ReadAllText(path));
                if (d != null) return new ConcurrentDictionary<string, AEntry>(d);
            }
        }
        catch { }
        return new ConcurrentDictionary<string, AEntry>();
    }

    static void Save() => Persist.Later(path, () => { lock (saveLock) return JsonConvert.SerializeObject(cache); });

    // название на русском (кириллица) или оригинал на русском языке
    public static bool HasRu(JObject c)
    {
        if ((bool?)c["kp_legacy"] == true || (bool?)c["lift_only"] == true) return true;      // тайтл из самого Кинопаба или Lift: он по определению доступен
        string t = (string)c["title"] ?? (string)c["name"] ?? "";
        if ((string)c["original_language"] == "ru") return true;
        return reCyr.IsMatch(t);
    }

    // Найденный источник больше не спрашиваем. Если карточка уже есть, а шильдика нет:
    // через 12 часов, ещё через 12, затем через 24. Дальше — при включении приставки и при открытии карточки.
    // Нет дорожки нигде — карточка скрыта и перепроверяется раз в час, пока приставка включена.
    const long HiddenGap = 3600;
    const long Gap12 = 12 * 3600;
    const long Gap24 = 24 * 3600;
    class Mark { public bool show; public bool kp; public bool an; public long at; public long asked; public int tries; public bool anime; public string media; public string title; public string orig; public string date; }

    static long probeAt;
    static bool probeOk;

    // JacRed считается живым, если на заведомо популярный запрос отвечает результатами. Иначе «раздач нет» ничего не значит:
    // при недоступном JacRed карточки не прячем и ничего не запоминаем.
    static async Task<bool> JacredAlive()
    {
        if (Now - probeAt < 300) return probeOk;
        try
        {
            var arr = await JacredSearch.Aggregate("Query=" + Uri.EscapeDataString("Матрица"), applyHideFilter: false);
            probeOk = arr.Count > 0;
        }
        catch { probeOk = false; }
        probeAt = Now;
        return probeOk;
    }

    static bool TitleMatch(string query, string title)
    {
        var words = Regex.Split(query.ToLowerInvariant(), @"[^\p{L}\d]+").Where(w => w.Length >= 4).ToList();
        if (words.Count == 0) return true;
        string t = title.ToLowerInvariant();
        int hit = words.Count(w => t.Contains(w));
        return hit >= Math.Max(1, (words.Count + 1) / 2);
    }

    // живая раздача с русской озвучкой: сиды > 0 и (язык rus, озвучка в данных или в названии)
    static async Task<bool?> TorrentRu(JObject c, string profileId, bool noCam = false)
    {
        string ru = (string)c["title"] ?? (string)c["name"] ?? "";
        string orig = (string)c["original_title"] ?? (string)c["original_name"] ?? "";
        var queries = new[] { ru, orig }.Where(q => !string.IsNullOrWhiteSpace(q) && !reCjk.IsMatch(q)).Distinct().ToList();
        bool ruOrig = (string)c["original_language"] == "ru";
        int minH = TorrentQuality.MinQualityHeight();
        JObject best = null;
        DateTimeOffset? latest = null;
        bool complete = queries.Count > 0;
        int bestRank = int.MinValue, bestTier = int.MinValue, bestSd = int.MinValue;

        foreach (var q in queries)
        {
            JArray results;
            try
            {
                var search = await JacredSearch.Search("Query=" + Uri.EscapeDataString(q), applyHideFilter: true, profileId: profileId);
                results = search.Results;
                complete &= search.Complete;
            }
            catch { complete = false; continue; }
            foreach (var r in results.Children<JObject>())
            {
                if (!int.TryParse((string)r["Seeders"] ?? "0", out int seeders) || seeders <= 0) continue;
                string title = (string)r["Title"] ?? "";
                if (!TitleMatch(q, title)) continue;
                bool movie = (string)c["media_type"] == "movie" || (c["name"] == null && c["original_name"] == null && c["first_air_date"] == null);
                string date = ((string)c["release_date"] ?? "").Split('-')[0];
                if (movie && int.TryParse(date, out int cardYear) && !ReleasePolicy.MovieYearFits(title, cardYear, ru + " " + orig)) continue;
                if (ReleasePolicy.Hide(r, profileId)) continue;
                if (ReleasePolicy.BlockedQuality(r, profileId, noCam ? CamBlock : null)) continue;
                if (!TorrentQuality.AllowedForCap(r, 0, minH, strictUnknown: true)) continue;
                if (!ruOrig && !ReleasePolicy.HasRuAudio(r)) continue;
                if (DateTimeOffset.TryParse((string)r["PublishDate"], System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal, out var published)
                    && published <= DateTimeOffset.UtcNow && (latest == null || published > latest))
                    latest = published;
                int typeRank = ReleasePolicy.TypeRankScore(CardQuality.TypeLabel(title));
                int tier = CardQuality.Tier(title);
                if (best == null || ReleasePolicy.BetterRelease(typeRank, tier, seeders, bestRank, bestTier, bestSd))
                {
                    best = r;
                    bestRank = typeRank;
                    bestTier = tier;
                    bestSd = seeders;
                }
            }
        }
        if (best == null) return complete ? false : null;
        string media = (string)c["media_type"] ?? ((c["name"] != null || c["original_name"] != null) ? "tv" : "movie");
        ReleasePolicy.Track(media, (long?)c["id"] ?? 0, (string)best["Title"] ?? "", profileId, latest);
        return true;
    }

    static readonly ConcurrentDictionary<string, Mark> marks = new();
    readonly record struct QueueJob(string media, long id, string prof, string profileId, bool force, bool noCam, string title, string orig, string date, bool anime);
    static readonly ConcurrentQueue<QueueJob> queue = new();
    static readonly ConcurrentDictionary<string, byte> queued = new();
    static int pumping;

    static void Stamp(JObject c, string media, string profileId)
    {
        long id = (long?)c["id"] ?? 0;
        long kp = (long?)c["kp_id"] ?? KpMap.CachedKp(media, id);
        if (kp > 0) c["kp_id"] = kp;
        if (id > 0 && LiftEnabledFor(profileId) && LiftRuntime.IsConfigured)
        {
            var lb = LiftBindings.GetTitle(media, id);
            long lfItemId = (long?)lb?["item"] ?? 0;
            if ((string)lb?["status"] == "matched" && lfItemId > 0)
            {
                int minH = TorrentQuality.MinQualityHeight();
                int lfMaxH = (int?)LiftPlaylistCache.Get(lfItemId, allowStale: true)?["max_quality_height"] ?? 0;
                if (minH <= 0 || lfMaxH <= 0 || lfMaxH >= minH)
                    c["lf_has"] = true;
            }
        }
        if (id > 0 && TeamPlayEnabledFor(profileId))
        {
            var tpe = TeamPlayStore.Get(media, id);
            int devCap = DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device);
            if (TeamPlayStore.HasEligibleVariant(tpe, devCap))
                c["tt_has"] = true;
        }
    }

    static int hydrated;

    static void Hydrate()
    {
        if (Interlocked.Exchange(ref hydrated, 1) != 0) return;
        foreach (var kv in cache)
        {
            var p = kv.Key.Split(':');
            if ((p.Length != 4 && p.Length != 5) || !long.TryParse(p[1], out _)) continue;
            var e = kv.Value;
            marks[kv.Key] = new Mark { show = e.ok, kp = e.kp || e.final, an = e.an, at = e.at, asked = e.asked, tries = e.tries, anime = e.anime, media = e.media ?? p[0], title = e.title, orig = e.orig, date = e.date };
        }
    }

    static void Remember(string key, string media, bool show, bool kp, bool an, long asked, int tries, bool anime, JObject c, long epoch)
    {
        var mark = new Mark
        {
            show = show, kp = kp, an = an, at = Now, asked = asked, tries = tries, anime = anime, media = media,
            title = (string)c["title"] ?? (string)c["name"] ?? "",
            orig = (string)c["original_title"] ?? (string)c["original_name"] ?? "",
            date = (string)c["release_date"] ?? (string)c["first_air_date"] ?? ""
        };
        const int MaxAvailCache = 10000;
        bool wrote = false;
        lock (saveLock)
        {
            if (Volatile.Read(ref clearEpoch) == epoch)
            {
                marks[key] = mark;
                cache[key] = new AEntry { ok = show, final = kp && (!anime || an), kp = kp, an = an, at = mark.at, asked = asked, tries = tries, anime = anime, media = media, title = mark.title, orig = mark.orig, date = mark.date };
                if (cache.Count > MaxAvailCache)
                {
                    foreach (var old in cache.ToArray().OrderBy(x => x.Value.at).Take(MaxAvailCache / 5))
                        cache.TryRemove(old.Key, out _);
                }
                if (marks.Count > MaxAvailCache)
                {
                    foreach (var old in marks.ToArray().OrderBy(x => x.Value.at).Take(MaxAvailCache / 5))
                        marks.TryRemove(old.Key, out _);
                }
                wrote = true;
            }
        }
        if (wrote)
        {
            Save();
            try
            {
                var parts = key.Split(':');
                if (parts.Length >= 2 && long.TryParse(parts[1], out long tid))
                    CatalogRegistry.UpsertTorrentSignal(media, tid, show);
            }
            catch { }
        }
    }

    public static object Stats()
    {
        int entries = 0, ok = 0, fail = 0, finalCount = 0;
        long bytes = 0;
        foreach (var kv in cache)
        {
            entries++;
            if (kv.Value.ok) ok++; else fail++;
            if (kv.Value.final) finalCount++;
        }
        try { if (File.Exists(path)) bytes = new FileInfo(path).Length; } catch { }
        return new { entries, ok, fail, final_count = finalCount, queue = queue.Count, pumping = Volatile.Read(ref pumping) != 0, cache_bytes = bytes, strict = StrictGlobal };
    }

    public static void Clear()
    {
        lock (saveLock)
        {
            Interlocked.Increment(ref clearEpoch);
            probeAt = 0;
            cache.Clear();
            marks.Clear();
            queued.Clear();
            while (queue.TryDequeue(out _)) { }
            Volatile.Write(ref hydrated, 1);
        }
        Save();
        KinoPubCardsController.InvalidateStripsDebounced();
    }

    public static bool? CachedOk(string media, long id, string profileId, bool noCam = false)
    {
        if (id <= 0) return false;
        Hydrate();
        string key = CacheKey(media, id, profileId, noCam);
        if (marks.TryGetValue(key, out var m))
            return m.show;
        // Fallback strictly within same profileId, policy_rev, lift flag, and noCam mode (may differ only by _tp1)
        var p = Profiles.Get(profileId);
        long rev = (long?)p?["policy_rev"] ?? 0;
        string strictPrefix = media + ":" + id + ":" + profileId + ":" + rev + (LiftEnabledFor(profileId) ? ":l1" : ":l0");
        foreach (var kv in cache)
        {
            if (!kv.Key.StartsWith(strictPrefix, StringComparison.Ordinal)) continue;
            if (kv.Key.Length > strictPrefix.Length && kv.Key[strictPrefix.Length] != '_') continue;
            if (kv.Key.EndsWith("_nc1", StringComparison.Ordinal) != noCam) continue;
            return kv.Value.ok;
        }
        return null;
    }

    public static void EnqueueBackground(JObject c, string media, string prof, string profileId, bool noCam = false)
    {
        long id = (long?)c["id"] ?? 0;
        if (id <= 0) return;
        Enqueue(media, id, prof, profileId, force: false, noCam: noCam,
            title: (string)c["title"] ?? (string)c["name"] ?? "",
            orig: (string)c["original_title"] ?? (string)c["original_name"] ?? "",
            date: (string)c["release_date"] ?? (string)c["first_air_date"] ?? "",
            anime: CardKind.IsAnime(c));
        Pump();
    }

    static bool Complete(Mark m) => m.kp && (!m.anime || m.an);
    static long BadgeWait(int tries) => tries <= 1 ? Gap12 : tries == 2 ? Gap12 : tries == 3 ? Gap24 : long.MaxValue;
    static bool BadgeDue(Mark m) => m.show && !Complete(m) && (m.tries == 0 || Now - m.asked >= BadgeWait(m.tries));
    static bool HiddenDue(Mark m) => !m.show && Now - m.at >= HiddenGap;
    static bool Settled(Mark m) => m != null && (Complete(m) || (m.show && !BadgeDue(m)) || (!m.show && !HiddenDue(m)));

    // Раз в час, только при включённой приставке: снова спрашиваем то, что раньше не нашли.
    public static void Open(string media, long id, string prof)
    {
        if ((media != "movie" && media != "tv") || id <= 0) return;
        Hydrate();
        string profileId = Profiles.CurrentId;
        if (marks.TryGetValue(CacheKey(media, id, profileId), out var hit) && Now - hit.at < 300) return;
        Enqueue(media, id, prof, profileId, force: true);
        Pump();
    }

    public static void Wake() => Recheck(force: true);

    public static void Recheck() => Recheck(force: false);

    static void Recheck(bool force)
    {
        Hydrate();
        var awake = DeviceStore.AwakeKpProfiles();
        if (awake.Count == 0) return;
        string prof = awake[0];
        foreach (var kv in marks)
        {
            if (force ? Complete(kv.Value) : Settled(kv.Value)) continue;
            var p = kv.Key.Split(':');
            if (p.Length is 4 or 5 && long.TryParse(p[1], out long id))
            {
                bool noCam = p.Length == 5 && p[4].EndsWith("_nc1", StringComparison.Ordinal);
                if (kv.Key == CacheKey(p[0], id, p[2], noCam))
                    Enqueue(p[0], id, prof, p[2], force, noCam, kv.Value.title, kv.Value.orig, kv.Value.date, kv.Value.anime);
            }
        }
        Pump();
    }

    static void Enqueue(string media, long id, string prof, string profileId, bool force = false, bool noCam = false, string title = null, string orig = null, string date = null, bool anime = false)
    {
        if (id <= 0) return;
        if (!queued.TryAdd(CacheKey(media, id, profileId, noCam), 0)) return;
        queue.Enqueue(new QueueJob(media, id, string.IsNullOrEmpty(prof) ? KpStore.DefaultProfile : prof, profileId, force, noCam, title, orig, date, anime));
    }

    static void Pump()
    {
        if (Interlocked.CompareExchange(ref pumping, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                bool gap = false;
                while (queue.TryDequeue(out var job))
                {
                    string key = CacheKey(job.media, job.id, job.profileId, job.noCam);
                    queued.TryRemove(key, out _);
                    if (!job.force && marks.TryGetValue(key, out var have) && Settled(have)) continue;
                    if (gap) await Task.Delay(TimeSpan.FromSeconds(5));
                    gap = true;
                    bool was = marks.TryGetValue(key, out var prev) && prev.show;
                    var card = new JObject { ["id"] = job.id, ["media_type"] = job.media };
                    if (marks.TryGetValue(key, out var named))
                    {
                        card["title"] = named.title; card["original_title"] = named.orig; card["release_date"] = named.date;
                        if (named.anime) card["genre_ids"] = new JArray(16);
                        if (job.media == "tv") { card["name"] = named.title; card["original_name"] = named.orig; card["first_air_date"] = named.date; }
                    }
                    else
                    {
                        if (!string.IsNullOrEmpty(job.title)) card["title"] = job.title;
                        if (!string.IsNullOrEmpty(job.orig)) card["original_title"] = job.orig;
                        if (!string.IsNullOrEmpty(job.date)) card["release_date"] = job.date;
                        if (job.anime) card["genre_ids"] = new JArray(16);
                        if (job.media == "tv")
                        {
                            if (!string.IsNullOrEmpty(job.title)) card["name"] = job.title;
                            if (!string.IsNullOrEmpty(job.orig)) card["original_name"] = job.orig;
                            if (!string.IsNullOrEmpty(job.date)) card["first_air_date"] = job.date;
                        }
                    }
                    try { await Resolve(card, job.media, job.prof, job.profileId, remote: true, force: job.force, strict: false, noCam: job.noCam); }
                    catch { }
                    if (!was && marks.TryGetValue(key, out var now) && now.show)
                    {
                        KpBridge.TouchLists();
                        KinoPubCardsController.InvalidateStripsDebounced();
                    }
                }
            }
            finally { Interlocked.Exchange(ref pumping, 0); if (!queue.IsEmpty) Pump(); }
        });
    }

    static async Task<bool> Resolve(JObject c, string media, string prof, string profileId, bool remote, bool force = false, bool strict = false, bool noCam = false)
    {
        long id = (long?)c["id"] ?? 0;
        if (id <= 0) return false;
        Hydrate();
        string key = CacheKey(media, id, profileId, noCam);
        bool allowKp = KpStore.HasToken(prof);
        bool kpAvailable = KpAvailable(prof);
        marks.TryGetValue(key, out var hit);
        if (!force && hit != null && (kpAvailable || !hit.kp) && Settled(hit) && !(remote && BadgeDue(hit)))
        {
            Stamp(c, media, profileId);
            return hit.show;
        }

        long epoch = Volatile.Read(ref clearEpoch);
        var sem = remote ? bgGate : gate;
        await sem.WaitAsync();
        try
        {
            marks.TryGetValue(key, out hit);
            if (!force && hit != null && (kpAvailable || !hit.kp) && Settled(hit) && !(remote && BadgeDue(hit)))
            {
                Stamp(c, media, profileId);
                return hit.show;
            }
            bool jacred = false, unknown = false;
            bool kp = kpAvailable && hit?.kp == true, anime = hit?.an == true;
            bool wasAnime = (hit?.anime ?? false) || CardKind.IsAnime(c);
            try
            {
                if (PlexClient.Ready())
                {
                    await PlexClient.EnsureIndex();
                    if (PlexClient.All().Any(i => i.kind == media && i.tmdb == id)) jacred = true;
                }
            }
            catch { }

            long known = (long?)c["kp_id"] ?? KpMap.CachedKp(media, id);
            if (known > 0) { kp = kpAvailable; c["kp_id"] = known; }
            if (!jacred && remote)
            {
                if (!await JacredAlive()) unknown = true;
                else
                {
                    try
                    {
                        var torrent = await TorrentRu(c, profileId, noCam);
                        jacred = torrent == true;
                        unknown = torrent == null;
                    }
                    catch { unknown = true; }
                }
            }
            else if (!jacred && !remote)
            {
                // Strictly local on foreground scroll path: never block page pagination on JacRed HTTP.
                unknown = true;
            }
            if (remote && allowKp && !kp)
            {
                try
                {
                    KpMap.ReopenNegative(media, id, 0);
                    long found = await KpMap.LookupKp(media, id, prof);
                    if (found > 0) { kp = true; c["kp_id"] = found; }
                }
                catch { unknown = true; }
            }
            if (!anime && wasAnime)
            {
                if (remote)
                {
                    try
                    {
                        var resolved = await AnimeCatalog.Resolve(media, id);
                        anime = resolved != null && (bool?)resolved["ok"] == true && resolved["sources"] is JArray src && src.Count > 0;
                        unknown |= resolved == null || resolved["error"] != null;
                    }
                    catch { unknown = true; }
                }
                else
                {
                    try
                    {
                        var cachedAn = AnimeCatalog.Cached(media + ":" + id, allowStale: true, out _);
                        anime = cachedAn != null && (bool?)cachedAn["ok"] == true && cachedAn["sources"] is JArray src && src.Count > 0;
                    }
                    catch { }
                }
            }
            bool lift = false;
            if (LiftEnabledFor(profileId) && LiftRuntime.IsConfigured)
            {
                var lb = LiftBindings.GetTitle(media, id);
                if (lb == null && remote && !jacred && !kp && !anime)
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                        lb = await LiftMatcher.EnsureMatchedAsync(LiftRuntime.Client, media, id, cts.Token);
                    }
                    catch { }
                }
                if ((string)lb?["status"] == "matched" && ((long?)lb?["item"] ?? 0) > 0)
                {
                    lift = true;
                    c["lf_has"] = true;
                }
            }
            bool teamplay = false;
            bool tpActive = TeamPlayEnabledFor(profileId) && TeamPlayStore.LoadAuth() != null;
            if (tpActive)
            {
                var tpe = TeamPlayStore.Get(media, id);
                int devCap = DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device);
                if (TeamPlayStore.HasEligibleVariant(tpe, devCap))
                {
                    teamplay = true;
                    c["tt_has"] = true;
                }
                else if (media == "movie" && tpe == null)
                {
                    string tt = (string)c["title"] ?? (string)c["name"] ?? "";
                    string to = (string)c["original_title"] ?? (string)c["original_name"] ?? "";
                    string dt = ((string)c["release_date"] ?? "").Split('-')[0];
                    int yr = int.TryParse(dt, out int py) ? py : 0;
                    if (TeamPlayStore.FindRawMovie(tt, to, yr) != null)
                    {
                        teamplay = true;
                        c["tt_has"] = true;
                    }
                }
                else if (media == "tv" && tpe != null && tpe.Entitled)
                {
                    teamplay = true;
                    c["tt_has"] = true;
                }
            }
            if (!remote && !jacred && !kp && !anime && !lift && !teamplay)
            {
                if (!unknown && !allowKp && !wasAnime && !(LiftEnabledFor(profileId) && LiftRuntime.IsConfigured) && !tpActive)
                    Remember(key, media, false, kp, anime, hit?.asked ?? 0, hit?.tries ?? 0, wasAnime, c, epoch);
                return !strict;
            }
            bool show = jacred || kp || anime || lift || teamplay || (!remote && !strict && unknown);
            if (remote && !show && unknown) return !strict;
            Remember(key, media, show, kp, anime, remote ? Now : (hit?.asked ?? 0), remote ? (hit?.tries ?? 0) + 1 : (hit?.tries ?? 0), wasAnime, c, epoch);
            return show || (remote && unknown);
        }
        finally { sem.Release(); }
    }

    static async Task<bool> Check(JObject c, string media, string tok, string prof, string profileId, bool strict = false, bool noCam = false)
    {
        _ = tok;
        string kind = (string)c["media_type"];
        if (kind == "movie" || kind == "tv") media = kind;
        long id = (long?)c["id"] ?? 0;
        Hydrate();
        string key = CacheKey(media, id, profileId, noCam);
        if (marks.TryGetValue(key, out var hit) && (!hit.kp || KpAvailable(prof)) && Settled(hit))
        {
            Stamp(c, media, profileId);
            if (hit.show && Now - hit.at >= 3 * 3600)
            {
                Enqueue(media, id, prof, profileId, force: true, noCam: noCam,
                    title: (string)c["title"] ?? (string)c["name"] ?? "",
                    orig: (string)c["original_title"] ?? (string)c["original_name"] ?? "",
                    date: (string)c["release_date"] ?? (string)c["first_air_date"] ?? "",
                    anime: CardKind.IsAnime(c));
                Pump();
            }
            return hit.show;
        }
        bool local = await Resolve(c, media, prof, profileId, remote: false, strict: strict, noCam: noCam);
        if (!marks.TryGetValue(key, out var saved) || !Settled(saved))
            Enqueue(media, id, prof, profileId, force: false, noCam: noCam,
                title: (string)c["title"] ?? (string)c["name"] ?? "",
                orig: (string)c["original_title"] ?? (string)c["original_name"] ?? "",
                date: (string)c["release_date"] ?? (string)c["first_air_date"] ?? "",
                anime: CardKind.IsAnime(c));
        Pump();
        return local;
    }

    public readonly record struct FilterResult(int Dropped, int TimedOut);

    // Убирает из списка карточки без русского названия и без русской озвучки. budgetMs — сколько ждём проверку.
    public static async Task<FilterResult> Filter(JArray cards, string media, string tok, string prof, int budgetMs = 2200, bool strict = false, bool noCam = false)
    {
        string profileId = Profiles.CurrentId;
        bool effStrict = strict && StrictGlobal;
        int dropped = 0, timedOut = 0;
        try
        {
            foreach (var c in cards.Children<JObject>().Where(x => (string)x["media_type"] != "person" && (bool?)x["lift_only"] != true && !HasRu(x)).ToList())
            {
                c.Remove();
                dropped++;
            }

            var list = cards.Children<JObject>().Where(x => (string)x["media_type"] != "person" && (bool?)x["lift_only"] != true && long.TryParse(x["id"]?.ToString(), out long lid) && lid > 0).ToList();
            var resolved = new ConcurrentDictionary<(string media, long id), bool>();
            var tasks = list.Select(async c =>
            {
                if (!long.TryParse(c["id"]?.ToString(), out long cid) || cid <= 0) return;
                string cardMedia = (string)c["media_type"] is "movie" or "tv" ? (string)c["media_type"] : media;
                try { resolved[(cardMedia, cid)] = await Check(c, cardMedia, tok, prof, profileId, effStrict, noCam); } catch { }
            }).ToList();

            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(budgetMs));
            var droppedByTimeout = new HashSet<(string media, long id)>();
            foreach (var c in list)
            {
                if (!long.TryParse(c["id"]?.ToString(), out long cid) || cid <= 0) continue;
                string cardMedia = (string)c["media_type"] is "movie" or "tv" ? (string)c["media_type"] : media;
                if (resolved.TryGetValue((cardMedia, cid), out bool ok))
                {
                    if (!ok) { c.Remove(); dropped++; }
                }
                else if (effStrict)
                {
                    c.Remove();
                    dropped++;
                    timedOut++;
                    droppedByTimeout.Add((cardMedia, cid));
                }
            }

            _ = Task.WhenAll(tasks).ContinueWith(_ =>
            {
                Save();
                if (droppedByTimeout.Count > 0 && droppedByTimeout.Any(k => resolved.TryGetValue(k, out bool ok) && ok))
                    KinoPubCardsController.InvalidateStripsDebounced();
            });
        }
        catch { }
        return new FilterResult(dropped, timedOut);
    }
}
