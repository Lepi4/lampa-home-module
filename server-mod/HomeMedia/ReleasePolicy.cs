using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Единые правила «есть ли русская аудиодорожка» и «какое качество не пускать в ленты».
// Используется Availability (ленты), KpSearch (поиск) и KpUnified (quality bump).
public static class ReleasePolicy
{
    static readonly Regex reSubs = new(@"\bСТ\b|\[СТ\]|\bSub\b|\bSUB\b|субтитр", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex reRu = new(@"Дубл|\bMVO\b|\bDVO\b|\bAVO\b|\bПМ\b|\bЛД\b|\bЛМ\b|\bАП\b|озвуч|Многоголос|Закадров|\bDUB\b|\bRUS\b|\bLostFilm\b|\bHDRezka\b|\bRed\s+Head\s+Sound\b|\bAniLibria\b|\bAniDub\b|\bSHIZA\b|\bUltradox\b|\bTVShows\b|\bNewStudio\b|\bAlexFilm\b|\bColdFilm\b|\bBaibaKo\b|\bJaskier\b|\bRuDub\b|\bOctopus\b|\bViruseProject\b|\bFlarrow\s+Films\b|\bIdeaFilm\b|\bKerob\b|\bКубик\s+в\s+кубе\b|\bСыендук\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    public const int RuClassifierVersion = 4;
    static readonly string[] TypeRank = { "TS", "DVD", "HDRIP", "WEBRIP", "WEBDL", "BDRIP" };
    static readonly HashSet<string> Cam = new(StringComparer.OrdinalIgnoreCase)
        { "TS", "CAMRIP", "CAM", "HDCAM", "TC", "TELESYNC", "TELECINE", "SCREENER", "DVDSCR", "TSRIP" };

    public static JObject SettingsFor(string profileId) =>
        (JObject)(Profiles.Get(profileId)?["settings"] ?? new JObject());

    public static JObject Settings => SettingsFor(Profiles.CurrentId);

    public static bool AllowSubtitlesOnlyFor(string profileId) =>
        (bool?)SettingsFor(profileId)["allow_subtitles_only"] == true;

    public static bool AllowSubtitlesOnly => AllowSubtitlesOnlyFor(Profiles.CurrentId);

    // KinoPub — русскоязычный источник: его файлы считаются русской озвучкой,
    // даже если торрент-индекс для этой серии молчит или видит только СТ.
    public static bool TrustKinopubAudioFor(string profileId) =>
        (bool?)SettingsFor(profileId)["kinopub_ru_audio"] != false;

    public static bool TrustKinopubAudio => TrustKinopubAudioFor(Profiles.CurrentId);

    public static string NormType(string t)
    {
        if (string.IsNullOrWhiteSpace(t)) return "";
        t = t.Trim().ToUpperInvariant();
        return Cam.Contains(t) ? "TS" : t;
    }

    public static bool AllowedType(string t) => Array.IndexOf(TypeRank, NormType(t)) >= 0;

    public static HashSet<string> BlockedFor(string profileId) =>
        new(((SettingsFor(profileId)["feed_block_quality"] as JArray) ?? new JArray())
            .Select(x => NormType((string)x))
            .Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);

    public static HashSet<string> Blocked => BlockedFor(Profiles.CurrentId);

    static int Rank(string type)
    {
        type = NormType(type);
        for (int i = 0; i < TypeRank.Length; i++) if (TypeRank[i] == type) return i;
        return -1;
    }

    public static int TypeRankScore(string type) => Rank(NormType(type));

    public static bool BetterRelease(int typeRank, int tier, int seeders, int curTypeRank, int curTier, int curSeeders)
        => typeRank > curTypeRank || (typeRank == curTypeRank && (tier > curTier || (tier == curTier && seeders > curSeeders)));


    public static bool IsSubtitlesOnly(string title) => reSubs.IsMatch(title ?? "") && !reRu.IsMatch(title ?? "");

    public static bool HasRuAudio(JObject r)
    {
        string t = (string)r["Title"] ?? "";
        var voices = r["info"]?["voices"] as JArray;
        var langs = r["languages"] as JArray;
        bool rus = langs != null && langs.Any(x => string.Equals((string)x, "rus", StringComparison.OrdinalIgnoreCase));
        return (voices != null && voices.Count > 0) || reRu.IsMatch(t) || rus;
    }

    // true => раздачу нужно скрыть, если профиль не разрешает релизы только с субтитрами
    public static bool Hide(JObject r, string profileId) =>
        IsSubtitlesOnly((string)r["Title"] ?? "") && !HasRuAudio(r) && !AllowSubtitlesOnlyFor(profileId);

    static readonly Regex ReleaseYear = new(@"(?<!\d)(?:19|20)\d{2}(?!\d)", RegexOptions.Compiled);

    // A same-title release from another year is a different film. 1920 is a frame size, not a year.
    // No year in the torrent title stays: an undated release is not evidence of the other film.
    public static bool MovieYearFits(string torrentTitle, int year, string nameContext = null)
    {
        if (year < 1900 || year > 2100) return true;
        var named = new HashSet<int>();
        if (!string.IsNullOrEmpty(nameContext))
            foreach (Match m in ReleaseYear.Matches(nameContext))
                if (int.TryParse(m.Value, out int namedYear) && namedYear != 1920) named.Add(namedYear);
        var found = new HashSet<int>();
        foreach (Match m in ReleaseYear.Matches(torrentTitle ?? ""))
        {
            if (!int.TryParse(m.Value, out int titleYear) || titleYear == 1920 || named.Contains(titleYear)) continue;
            found.Add(titleYear);
        }
        return found.Count == 0 || found.Contains(year);
    }

    static readonly Regex TitleTailCut = new(@"\(|\[|\bS\d{1,2}(?:E\d|\b)|\b\d{1,2}\s*сезон\b|(?<!\p{L})сезон\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex TrailingReleaseYear = new(@"[\s._]+(?:19|20)\d{2}[\s._]*$", RegexOptions.Compiled);
    static readonly Regex NonWord = new(@"[^\p{L}\d\s]+", RegexOptions.Compiled);
    static readonly Regex MultiSpace = new(@"\s+", RegexOptions.Compiled);

    static string NormalizeTitleForMatch(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = NonWord.Replace(s.ToLowerInvariant().Replace('ё', 'е'), " ");
        return MultiSpace.Replace(s, " ").Trim();
    }

    public static bool SeriesTitleFits(string torrentTitle, string ruName, string origName, string fallbackTitle = null)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in new[] { ruName, origName, fallbackTitle })
        {
            string norm = NormalizeTitleForMatch(candidate);
            if (norm.Length > 0) targets.Add(norm);
        }
        if (targets.Count == 0) return true;
        foreach (var rawSeg in (torrentTitle ?? "").Split(new[] { '/', '|' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string seg = rawSeg.Trim();
            var cut = TitleTailCut.Match(seg);
            if (cut.Success) seg = seg.Substring(0, cut.Index);
            string normSeg = NormalizeTitleForMatch(seg);
            if (normSeg.Length > 0 && targets.Contains(normSeg)) return true;
            var yearCut = TrailingReleaseYear.Match(seg);
            if (yearCut.Success && yearCut.Index > 0)
            {
                string normNoYear = NormalizeTitleForMatch(seg.Substring(0, yearCut.Index));
                if (normNoYear.Length > 0 && targets.Contains(normNoYear)) return true;
            }
        }
        return false;
    }

    public static bool SeriesYearFits(string torrentTitle, int firstYear, string nameContext = null)
    {
        if (firstYear < 1900 || firstYear > 2100) return true;
        int maxYear = DateTime.UtcNow.Year + 1;
        var named = new HashSet<int>();
        if (!string.IsNullOrEmpty(nameContext))
            foreach (Match m in ReleaseYear.Matches(nameContext))
                if (int.TryParse(m.Value, out int ny) && ny != 1920) named.Add(ny);
        var found = new HashSet<int>();
        foreach (Match m in ReleaseYear.Matches(torrentTitle ?? ""))
        {
            if (!int.TryParse(m.Value, out int ty) || ty == 1920 || named.Contains(ty)) continue;
            found.Add(ty);
        }
        return found.Count == 0 || found.Any(y => y >= firstYear && y <= maxYear);
    }

    public static bool EpisodeWithinBounds(int s, int e, Dictionary<int, int> seasonCounts)
    {
        if (s <= 0 || e <= 0) return false;
        if (seasonCounts == null || seasonCounts.Count == 0) return true;
        int maxSeason = seasonCounts.Keys.Max();
        if (s > maxSeason + 1) return false;
        if (seasonCounts.TryGetValue(s, out int cnt)) return e <= cnt + 2;
        return e <= 30;
    }

    internal static (string ruName, string origName, bool ruOrig, int firstYear, Dictionary<int, int> seasonCounts) ExtractSeriesMeta(JObject card)
    {
        string ruName = ((string)card?["name"] ?? (string)card?["title"] ?? "").Trim();
        string origName = ((string)card?["original_name"] ?? (string)card?["original_title"] ?? "").Trim();
        bool ruOrig = string.Equals((string)card?["original_language"], "ru", StringComparison.OrdinalIgnoreCase);
        string fd = (string)card?["first_air_date"] ?? (string)card?["release_date"] ?? "";
        int firstYear = fd.Length >= 4 && int.TryParse(fd.Substring(0, 4), out int fy) ? fy : 0;
        var counts = new Dictionary<int, int>();
        if (card?["seasons"] is JArray seasons)
        {
            foreach (var s in seasons.OfType<JObject>())
            {
                int sn = (int?)s["season_number"] ?? 0;
                int ec = (int?)s["episode_count"] ?? 0;
                if (sn > 0 && ec > 0) counts[sn] = ec;
            }
        }
        return (ruName, origName, ruOrig, firstYear, counts);
    }

    static HashSet<string> MergeBlocked(string profileId, IEnumerable<string> extraBlocked)
    {
        var set = BlockedFor(profileId);
        if (extraBlocked != null)
            foreach (var x in extraBlocked)
            {
                string norm = NormType(x);
                if (norm.Length > 0) set.Add(norm);
            }
        return set;
    }

    public static bool BlockedQuality(JObject r, string profileId, IEnumerable<string> extraBlocked = null)
    {
        string type = NormType(CardQuality.TypeLabel((string)r["Title"] ?? ""));
        return type.Length > 0 && MergeBlocked(profileId, extraBlocked).Contains(type);
    }

    // Метка на постере («TS», «TS HD») принадлежит скрытому типу. Карточка уже попала в список,
    // если проверка раздачи не успела: из ленты её убираем по самой метке.
    public static bool LabelBlocked(string label, string profileId, IEnumerable<string> extraBlocked = null)
    {
        if (string.IsNullOrWhiteSpace(label)) return false;
        var blocked = MergeBlocked(profileId, extraBlocked);
        if (blocked.Count == 0) return false;
        foreach (var tok in label.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (blocked.Contains(NormType(tok))) return true;
        return false;
    }

    public static void DropBlocked(JArray cards, IEnumerable<string> extraBlocked = null)
    {
        string profileId = Profiles.CurrentId;
        if (cards == null || MergeBlocked(profileId, extraBlocked).Count == 0) return;
        foreach (var c in cards.Children<JObject>().ToList())
        {
            string q = (string)c["release_quality"] ?? (string)c["cp_quality"] ?? "";
            if (LabelBlocked(q, profileId, extraBlocked)) c.Remove();
        }
    }

    public static void Track(string media, long tmdb, string title, string profileId, DateTimeOffset? published = null)
    {
        if (tmdb <= 0) return;
        string type = NormType(CardQuality.TypeLabel(title));
        if (type.Length == 0) return;
        int tier = CardQuality.Tier(title);
        int rank = Rank(type);
        HomeDb.With(c =>
        {
            if (published != null)
                HomeDb.Exec(c, @"INSERT INTO release_torrent_fresh(profile_id,media,tmdb,published_at)
                    VALUES(@p,@m,@t,@at) ON CONFLICT(profile_id,media,tmdb) DO UPDATE SET
                    published_at=MAX(release_torrent_fresh.published_at,excluded.published_at)",
                    ("@p", profileId), ("@m", media), ("@t", tmdb), ("@at", published.Value.ToUnixTimeMilliseconds()));
            var row = HomeDb.Query(c,
                "SELECT type,tier FROM release_events WHERE profile_id=@p AND media=@m AND tmdb=@t",
                ("@p", profileId), ("@m", media), ("@t", tmdb)).FirstOrDefault();
            int oldTier = row?[1] is long l ? (int)l : -1;
            int oldRank = row?[0] is string s ? Rank(s) : -1;
            // Тип релиза старше разрешения: WEB-DL 720 не уступает TS 2160.
            if (row != null && !BetterRelease(rank, tier, 0, oldRank, oldTier, 0)) return;
            HomeDb.Exec(c, @"INSERT INTO release_events(profile_id,media,tmdb,type,tier,event_at)
                VALUES(@p,@m,@t,@ty,@ti,@at)
                ON CONFLICT(profile_id,media,tmdb) DO UPDATE SET type=@ty,tier=@ti,event_at=@at",
                ("@p", profileId), ("@m", media), ("@t", tmdb),
                ("@ty", type), ("@ti", tier), ("@at", HomeDb.Now()));
        });
    }

    public static long? BumpAt(string media, long tmdb)
    {
        var row = HomeDb.With(c => HomeDb.Query(c,
            "SELECT event_at FROM release_events WHERE profile_id=@p AND media=@m AND tmdb=@t",
            ("@p", Profiles.CurrentId), ("@m", media), ("@t", tmdb))).FirstOrDefault();
        return row?[0] is long l ? l : null;
    }

    public static List<(long id, long at)> RecentTorrents(string media)
    {
        return HomeDb.With(c => HomeDb.Query(c, @"SELECT tmdb,published_at FROM release_torrent_fresh
            WHERE profile_id=@p AND media=@m AND published_at>=@since ORDER BY published_at DESC,tmdb LIMIT 12",
            ("@p", Profiles.CurrentId), ("@m", media), ("@since", HomeDb.Now() - 7L * 86400_000))
            .Select(r => (Convert.ToInt64(r[0]), Convert.ToInt64(r[1]))).ToList());
    }

    static readonly HttpClient episodeHttp = new() { Timeout = TimeSpan.FromSeconds(7) };
    // null — источник не ответил / эпизод неизвестен (не скрываем); false — есть только СТ/Sub без русской озвучки.
    public static async Task<bool?> EpisodeHasRuAsync(string media, long tmdb, string title, int season, int episode)
    {
        if (tmdb <= 0 || season <= 0 || episode <= 0 || string.IsNullOrWhiteSpace(title)) return null;
        string profileId = Profiles.CurrentId;
        var cached = HomeDb.With(c => HomeDb.Query(c,
            "SELECT has_ru,checked_at FROM release_episodes WHERE profile_id=@p AND media=@m AND tmdb=@t AND season=@s AND episode=@e",
            ("@p", profileId), ("@m", media), ("@t", tmdb), ("@s", season), ("@e", episode))).FirstOrDefault();
        if (cached != null)
        {
            bool ru = Convert.ToInt64(cached[0]) != 0;
            long at = Convert.ToInt64(cached[1]);
            if (HomeDb.Now() - at < (ru ? 30L * 86400_000 : 6L * 3600_000)) return ru;
        }

        JObject card = null;
        try { card = await KpMap.TmdbCard(media, tmdb); } catch { }
        var meta = ExtractSeriesMeta(card);
        string nameCtx = $"{meta.ruName} {meta.origName} {title}";

        bool confirmedRu = false, foundSubtitlesOnly = false, complete = true;
        foreach (var q in new[] { $"{title} S{season:D2}E{episode:D2}", $"{title} {season}x{episode:D2}", title })
        {
            try
            {
                var (arr, answered) = await JacredSearch.Search("Query=" + Uri.EscapeDataString(q));
                complete &= answered;
                foreach (var r in arr.Children<JObject>())
                {
                    if (!int.TryParse((string)r["Seeders"] ?? "0", out int sd) || sd <= 0) continue;
                    string release = (string)r["Title"] ?? "";
                    if (!SeriesTitleFits(release, meta.ruName, meta.origName, title)) continue;
                    if (!SeriesYearFits(release, meta.firstYear, nameCtx)) continue;
                    if (!EpisodeWithinBounds(season, episode, meta.seasonCounts)) continue;
                    if (!ParseEpisodes(release).Contains((season, episode))) continue;
                    if (BlockedQuality(r, profileId)) continue;
                    if ((meta.ruOrig && !IsSubtitlesOnly(release)) || HasRuAudio(r)) { confirmedRu = true; break; }
                    foundSubtitlesOnly |= IsSubtitlesOnly(release);
                }
                if (confirmedRu) break;
            }
            catch { complete = false; }
        }
        if (!confirmedRu && !(complete && foundSubtitlesOnly)) return null;

        HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO release_episodes(profile_id,media,tmdb,season,episode,has_ru,checked_at)
            VALUES(@p,@m,@t,@s,@e,@ru,@at)
            ON CONFLICT(profile_id,media,tmdb,season,episode) DO UPDATE SET has_ru=@ru,checked_at=@at",
            ("@p", profileId), ("@m", media), ("@t", tmdb), ("@s", season), ("@e", episode),
            ("@ru", confirmedRu ? 1 : 0), ("@at", HomeDb.Now())));
        return confirmedRu;
    }

    // S01E07, S01E07-E08, 01x07, 01x01-07, «1 сезон: 1-7 серии».
    public static List<(int s, int e)> ParseEpisodes(string title)
    {
        var list = new List<(int s, int e)>();
        string t = title ?? "";
        foreach (Match m in Regex.Matches(t, @"S(?<s>\d{1,2})\s*\.?\s*E(?<e>\d{1,3})(?:\s*[-–]\s*E?(?<e2>\d{1,3}))?", RegexOptions.IgnoreCase))
        {
            int s = int.Parse(m.Groups["s"].Value), a = int.Parse(m.Groups["e"].Value);
            int b = m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value) : a;
            for (int e = a; e <= b; e++) list.Add((s, e));
        }
        foreach (Match m in Regex.Matches(t, @"(?<!\d)(?<s>\d{1,2})\s*[xх]\s*(?<e>\d{1,3})(?:\s*[-–]\s*(?<e2>\d{1,3}))?", RegexOptions.IgnoreCase))
        {
            int s = int.Parse(m.Groups["s"].Value), a = int.Parse(m.Groups["e"].Value);
            int b = m.Groups["e2"].Success ? int.Parse(m.Groups["e2"].Value) : a;
            for (int e = a; e <= b; e++) list.Add((s, e));
        }
        const string seasonBeforeNumber = @"(?<!\p{L})сезон\s*:?\s*(?<s>\d{1,2})[\s\)\]\[\(\:,/+]{1,20}(?:серии|серия|эпизоды)\s*:?\s*\+?(?<a>\d{1,3})(?:\s*[-–]\s*(?<b>\d{1,3}))?(?!\d)";
        const string seasonBeforePlus = @"(?<!\p{L})сезон\s*:?\s*(?<s>\d{1,2})[\s\)\]\[\(\:,/]{1,12}\+(?<a>\d{1,3})\s*(?:сери|эпизод)";
        const string seasonBeforeRange = @"(?<!\p{L})сезон\s*:?\s*(?<s>\d{1,2})[\s\)\]\[\(\:,/]{1,12}(?<a>\d{1,3})(?:\s*[-–]\s*(?<b>\d{1,3}))?(?:\s*,\s*\+?(?<c>\d{1,3}))?\s*(?:сери|эпизод|из\s+\d)";
        const string seasonAfterPlus = @"(?<!\d)(?<s>\d{1,2})\s*сезон[\s\)\]\[\(\:,/]{1,12}\+(?<a>\d{1,3})\s*(?:сери|эпизод)";
        const string seasonAfterWord = @"(?<!\d)(?<s>\d{1,2})\s*сезон[\s\)\]\[\(\:,/]{1,12}(?:серии|серия|эпизоды)\s*:?\s*\+?(?<a>\d{1,3})(?:\s*[-–]\s*(?<b>\d{1,3}))?(?!\d)";
        const string seasonAfterNumber = @"(?<!\d)(?<s>\d{1,2})\s*сезон[\s\)\]\[\(\:,/]{0,12}(?<a>\d{1,3})(?:\s*[-–]\s*(?<b>\d{1,3}))?(?:\s*(?:,|\+)\s*\+?(?<c>\d{1,3}))?\s*(?:сери|эпизод|из\s+\d)";
        foreach (Match range in Regex.Matches(t, $"{seasonBeforeNumber}|{seasonBeforePlus}|{seasonBeforeRange}|{seasonAfterPlus}|{seasonAfterWord}|{seasonAfterNumber}", RegexOptions.IgnoreCase))
        {
            int s = int.Parse(range.Groups["s"].Value), a = int.Parse(range.Groups["a"].Value);
            int b = range.Groups["b"].Success ? int.Parse(range.Groups["b"].Value) : a;
            if (a > 0 && b >= a && b - a <= 100 && b <= 200)
                for (int e = a; e <= b; e++) list.Add((s, e));
            if (range.Groups["c"].Success && int.TryParse(range.Groups["c"].Value, out int cVal) && cVal > 0 && cVal <= 200)
                list.Add((s, cVal));
        }
        return list.Where(ep => ep.s > 0 && ep.e > 0).Distinct().ToList();
    }

    // Горячий путь: только чтение индекса. null — ещё не индексировано (fail-open).
    public static bool? EpisodeRu(string media, long tmdb, int season, int episode)
    {
        ReleaseIndexer.EnsureClassifierVersion();
        var row = HomeDb.With(c => HomeDb.Query(c,
            "SELECT has_ru,checked_at FROM release_episodes WHERE profile_id=@p AND media=@m AND tmdb=@t AND season=@s AND episode=@e",
            ("@p", Profiles.CurrentId), ("@m", media), ("@t", tmdb), ("@s", season), ("@e", episode))).FirstOrDefault();
        // checked_at=0 — классификатор ещё не проверял серию; это unknown, а не «нет русской озвучки».
        if (row == null || Convert.ToInt64(row[1]) <= 0) return null;
        return Convert.ToInt64(row[0]) != 0;
    }

    public static Dictionary<long, Dictionary<(int s, int e), bool>> EpisodesRuBatch(string media, IEnumerable<long> tmdbs)
    {
        var result = new Dictionary<long, Dictionary<(int s, int e), bool>>();
        var ids = (tmdbs ?? Enumerable.Empty<long>()).Where(id => id > 0).Distinct().ToList();
        if (ids.Count == 0) return result;
        ReleaseIndexer.EnsureClassifierVersion();
        string pid = Profiles.CurrentId;
        HomeDb.With(c =>
        {
            for (int offset = 0; offset < ids.Count; offset += 500)
            {
                var chunk = ids.Skip(offset).Take(500).ToList();
                var pars = new List<(string, object)>(chunk.Count + 2) { ("@p", pid), ("@m", media) };
                var placeholders = new string[chunk.Count];
                for (int i = 0; i < chunk.Count; i++)
                {
                    string pname = "@t" + i;
                    placeholders[i] = pname;
                    pars.Add((pname, chunk[i]));
                }
                string sql = $"SELECT tmdb,season,episode,has_ru FROM release_episodes WHERE profile_id=@p AND media=@m AND checked_at>0 AND tmdb IN ({string.Join(",", placeholders)})";
                foreach (var r in HomeDb.Query(c, sql, pars.ToArray()))
                {
                    long t = Convert.ToInt64(r[0]);
                    int s = Convert.ToInt32(r[1]), e = Convert.ToInt32(r[2]);
                    bool ru = Convert.ToInt64(r[3]) != 0;
                    if (!result.TryGetValue(t, out var map)) result[t] = map = new Dictionary<(int s, int e), bool>();
                    map[(s, e)] = ru;
                }
            }
        });
        return result;
    }
}

// Сеть только в фоне. Горячий путь (ProfileAvailability/LastPlay) читает release_episodes.
public static class ReleaseIndexer
{
    static readonly SemaphoreSlim gate = new(2, 2);
    static readonly ConcurrentDictionary<string, Task> pending = new();
    static readonly ConcurrentDictionary<(string pid, string media, long tmdb), long> lastIndexedAt = new();
    static readonly object cooldownLock = new();

    public static void TryEnsureCooldown(string media, long tmdb, string title)
    {
        if (tmdb <= 0 || string.IsNullOrWhiteSpace(title)) return;
        string pid = Profiles.CurrentId;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var key = (pid, media, tmdb);
        lock (cooldownLock)
        {
            if (lastIndexedAt.TryGetValue(key, out long last) && nowMs - last < 900_000) return;
            lastIndexedAt[key] = nowMs;
            if (lastIndexedAt.Count > 512)
                foreach (var kv in lastIndexedAt.ToArray())
                    if (nowMs - kv.Value >= 900_000) lastIndexedAt.TryRemove(kv.Key, out _);
        }
        _ = Ensure(media, tmdb, title);
    }

    static volatile bool classifierOk;
    static readonly object classifierLock = new();

    internal static void EnsureClassifierVersion()
    {
        if (classifierOk) return;
        lock (classifierLock)
        {
            if (classifierOk) return;
            HomeDb.With(c =>
            {
                int v = int.TryParse(HomeDb.Get("release_classifier_ver"), out var x) ? x : 0;
                if (v < ReleasePolicy.RuClassifierVersion)
                {
                    HomeDb.Exec(c, "DELETE FROM release_episodes");
                    HomeDb.Set("release_classifier_ver", ReleasePolicy.RuClassifierVersion.ToString());
                }
            });
            classifierOk = true;
        }
    }

    public static Task Ensure(string media, long tmdb, string title)
    {
        if (tmdb <= 0 || string.IsNullOrWhiteSpace(title)) return Task.CompletedTask;
        string profileId = Profiles.CurrentId;
        string key = profileId + "|" + media + "|" + tmdb;
        return pending.GetOrAdd(key, k => Task.Run(async () =>
        {
            await gate.WaitAsync();
            try { await Refresh(media, tmdb, title, profileId); }
            catch { }
            finally { gate.Release(); pending.TryRemove(key, out _); }
        }));
    }

    static bool HasCjk(string s) => !string.IsNullOrEmpty(s) && s.Any(ch => (ch >= '\u3040' && ch <= '\u30FF') || (ch >= '\u4E00' && ch <= '\u9FFF') || (ch >= '\uAC00' && ch <= '\uD7AF'));

    static async Task Refresh(string media, long tmdb, string title, string profileId)
    {
        EnsureClassifierVersion();
        JObject card = null;
        try { card = await KpMap.TmdbCard(media, tmdb); } catch { }
        var meta = ReleasePolicy.ExtractSeriesMeta(card);
        string nameCtx = $"{meta.ruName} {meta.origName} {title}";

        var queries = new List<string>();
        foreach (var q in new[] { meta.ruName, meta.origName })
        {
            if (!string.IsNullOrWhiteSpace(q) && !HasCjk(q) && !queries.Any(x => string.Equals(x, q, StringComparison.OrdinalIgnoreCase)))
                queries.Add(q);
        }
        if (queries.Count == 0 && !string.IsNullOrWhiteSpace(title)) queries.Add(title.Trim());
        if (queries.Count == 0) return;

        var combined = new JArray();
        bool complete = true;
        foreach (var q in queries)
        {
            try
            {
                var (res, answered) = await JacredSearch.Search("Query=" + Uri.EscapeDataString(q));
                complete &= answered;
                foreach (var item in res.Children<JObject>()) combined.Add(item);
            }
            catch { complete = false; }
        }
        if (combined.Count == 0) return;

        var episodes = new Dictionary<(int s, int e), (bool ru, int tier, string type, int sd, int typeRank)>();
        foreach (var r in combined.Children<JObject>())
        {
            if (!int.TryParse((string)r["Seeders"] ?? "0", out int sd) || sd <= 0) continue;
            string t = (string)r["Title"] ?? "";
            if (!ReleasePolicy.SeriesTitleFits(t, meta.ruName, meta.origName, title)) continue;
            if (!ReleasePolicy.SeriesYearFits(t, meta.firstYear, nameCtx)) continue;
            if (ReleasePolicy.BlockedQuality(r, profileId)) continue;
            bool ru = (meta.ruOrig && !ReleasePolicy.IsSubtitlesOnly(t)) || ReleasePolicy.HasRuAudio(r);
            if (!ru && (!complete || !ReleasePolicy.IsSubtitlesOnly(t))) continue;
            int tier = CardQuality.Tier(t);
            string type = ReleasePolicy.NormType(CardQuality.TypeLabel(t));
            int typeRank = ReleasePolicy.TypeRankScore(type);
            foreach (var (s, e) in ReleasePolicy.ParseEpisodes(t))
            {
                if (!ReleasePolicy.EpisodeWithinBounds(s, e, meta.seasonCounts)) continue;
                var key = (s, e);
                if (!episodes.TryGetValue(key, out var cur))
                    episodes[key] = (ru, tier, type, sd, typeRank);
                else
                {
                    bool ru2 = cur.ru || ru;
                    if (ReleasePolicy.BetterRelease(typeRank, tier, sd, cur.typeRank, cur.tier, cur.sd))
                        episodes[key] = (ru2, tier, type, sd, typeRank);
                    else
                        episodes[key] = (ru2, cur.tier, cur.type, cur.sd, cur.typeRank);
                }
            }
        }
        foreach (var kv in episodes)
        {
            var (s, e) = kv.Key;
            var v = kv.Value;
            int tier = v.tier, sd = v.sd, typeRank = v.typeRank;
            string type = v.type;
            HomeDb.With(c =>
            {
                var row = HomeDb.Query(c,
                    "SELECT best_tier,best_type,seeders FROM release_episodes WHERE profile_id=@p AND media=@m AND tmdb=@t AND season=@s AND episode=@e",
                    ("@p", profileId), ("@m", media), ("@t", tmdb), ("@s", s), ("@e", e)).FirstOrDefault();
                if (row != null)
                {
                    int oldTier = Convert.ToInt32(row[0]);
                    string oldType = (string)row[1] ?? "";
                    int oldSd = Convert.ToInt32(row[2]);
                    int oldRank = ReleasePolicy.TypeRankScore(oldType);
                    if (!ReleasePolicy.BetterRelease(typeRank, tier, sd, oldRank, oldTier, oldSd))
                    {
                        tier = oldTier;
                        type = oldType;
                    }
                    if (oldSd > sd) sd = oldSd;
                }
                HomeDb.Exec(c, @"
                    INSERT INTO release_episodes(profile_id,media,tmdb,season,episode,has_ru,best_tier,best_type,seeders,checked_at)
                    VALUES(@p,@m,@t,@s,@e,@ru,@tier,@type,@sd,@at)
                    ON CONFLICT(profile_id,media,tmdb,season,episode) DO UPDATE SET
                      has_ru=MAX(release_episodes.has_ru,@ru),
                      best_tier=@tier,
                      best_type=@type,
                      seeders=@sd,
                      checked_at=@at",
                    ("@p", profileId), ("@m", media), ("@t", tmdb),
                    ("@s", s), ("@e", e), ("@ru", v.ru ? 1 : 0), ("@tier", tier),
                    ("@type", type), ("@sd", sd), ("@at", HomeDb.Now()));
            });
        }
    }
}
