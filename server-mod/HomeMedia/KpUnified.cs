using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Единые списки «Продолжить просмотр» и «История»: строятся по общей базе позиций (TimeCode, uid home),
// куда пишут и Lampa (торренты, онлайн-источники), и мост kino.pub.
public static class KpUnified
{
    public const int NoveltyYears = 3;
    public const int BestNoveltyMonths = 12;
    static string NoveltyFrom => DateTime.UtcNow.Date.AddYears(-NoveltyYears).ToString("yyyy-MM-dd");
    static readonly HttpClient Loop = new() { Timeout = TimeSpan.FromSeconds(30) };
    static readonly SemaphoreSlim Gate = new(8, 8);

    sealed class Entry
    {
        public long Tmdb;
        public string Media;
        public long LastAt;
        public double LastPct;
        public double LastPos;
        public bool LastDone;
        public string LastEv;
    }

    // Единый предикат «досмотрено» для строки дампа: явные completed/reset главнее, иначе общее правило IsDone с длительностью
    public static bool RowDone(JObject r)
    {
        string op = (string)r["op"];
        if (op == "reset") return false;
        if (op == "completed") return true;
        return IsDone((double?)r["position"] ?? 0, (double?)r["duration"] ?? 0, (double?)r["percent"] ?? 0);
    }

    // Недосмотренное по карточке: последняя по времени запись, если она не завершена (< 90%).
    // Единое правило: просмотрено — до конца осталось не больше 10 минут (и пройдена половина) или просмотр дошёл до конца
    public static bool IsDone(double pos, double dur, double pct)
        => dur > 0 && ((dur - pos <= Math.Min(600, dur * 0.12) && pos >= dur * 0.5) || pct >= 90 || pos / dur >= 0.90);

    public static async Task<JObject> Progress(string media, long tmdb)
    {
        var dump = await TlV2.DumpAsync();
        string card = $"{tmdb}_{media}";
        JObject last = null;
        long lastAt = -1;

        foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
        {
            if ((bool?)r["deleted"] == true || (string)r["card"] != card) continue;
            long at = (long?)r["watched_at"] ?? 0;
            if (at >= lastAt) { lastAt = at; last = r; }
        }

        if (last == null) return null;
        double pct = (double?)last["percent"] ?? 0, pos = (double?)last["position"] ?? 0, dur = (double?)last["duration"] ?? 0;
        if (dur <= 0 || pos <= 1 || IsDone(pos, dur, pct)) return null;

        int season = 0, episode = 0;
        var m = System.Text.RegularExpressions.Regex.Match((string)last["id"] ?? "", @"^tv-\d+-s(\d+)e(\d+)$");
        if (m.Success) { season = int.Parse(m.Groups[1].Value); episode = int.Parse(m.Groups[2].Value); }

        return new JObject
        {
            ["season"] = season,
            ["episode"] = episode,
            ["position"] = pos,
            ["duration"] = dur,
            ["percent"] = pct,
            ["remaining"] = Math.Round(dur - pos),
            ["watched_at"] = lastAt
        };
    }

    // Вышедшие серии по TMDB: сезон → число вышедших серий (в последнем сезоне — до последней вышедшей; будущие сезоны не считаются)
    static readonly System.Collections.Concurrent.ConcurrentDictionary<long, (DateTime at, Dictionary<int, int> aired)> airedCache = new();

    public static Dictionary<int,int> AiredFromCard(JObject card)
    {
        var last=card?["last_episode_to_air"];int sn=(int?)last?["season_number"]??0,ep=(int?)last?["episode_number"]??0;
        if(sn<=0||ep<=0)return null;var counts=new Dictionary<int,int>();
        foreach(var season in (card["seasons"] as JArray??new JArray()).Children<JObject>()){int n=(int?)season["season_number"]??0,c=(int?)season["episode_count"]??0;if(n>0&&n<=sn)counts[n]=n==sn?Math.Min(ep,c>0?c:ep):c;}
        counts[sn]=ep;return counts;
    }
    // Личные сериалы: сначала тайтл, у которого последняя вышедшая серия новее. Дата премьеры сюда не подходит —
    // иначе старый сериал с новой серией оказывается в конце. Фильм без серий сортируется по дате выхода.
    public static JArray Chronological(JArray cards)
    {
        DateTime Date(JObject c)
        {
            string value = (string)c["last_episode_to_air"]?["air_date"] ?? (string)c["last_air_date"] ?? (string)c["release_date"] ?? (string)c["first_air_date"];
            return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var d) && d.Date <= DateTime.UtcNow.Date ? d.Date : DateTime.MinValue;
        }
        return new JArray(cards.Children<JObject>().OrderByDescending(Date).ThenByDescending(c => (int?)c["last_episode_to_air"]?["season_number"] ?? 0).ThenByDescending(c => (int?)c["last_episode_to_air"]?["episode_number"] ?? 0).ThenBy(c => (string)c["name"] ?? (string)c["title"], StringComparer.Ordinal));
    }
    public static async Task<Dictionary<int, int>> AiredCounts(long tmdb)
    {
        if (airedCache.TryGetValue(tmdb, out var h) && DateTime.UtcNow - h.at < TimeSpan.FromHours(3)) return h.aired;
        try
        {
            var d = await KpMap.TmdbRaw($"tv/{tmdb}?language=ru");
            var l = d?["last_episode_to_air"];
            if (l == null || l.Type != JTokenType.Object) return null;
            int ls = (int?)l["season_number"] ?? 0, le = (int?)l["episode_number"] ?? 0;
            if (ls <= 0 || le <= 0) return null;
            var res = new Dictionary<int, int>();
            foreach (var se in ((JArray)(d["seasons"] ?? new JArray())).Children<JObject>())
            {
                int sn = (int?)se["season_number"] ?? 0, cnt = (int?)se["episode_count"] ?? 0;
                if (sn <= 0 || sn > ls) continue;                         // спецвыпуски (сезон 0) и невышедшие сезоны не считаем
                res[sn] = sn == ls ? Math.Min(le, cnt > 0 ? cnt : le) : cnt;
            }
            if (!res.ContainsKey(ls)) res[ls] = le;
            airedCache[tmdb] = (DateTime.UtcNow, res);
            return res;
        }
        catch { return null; }
    }

    // Просмотренные серии по данным Кинопаба (там отмечено то, что смотрели вне Lampa); кэш 10 минут
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime at, HashSet<(int, int)> seen)> kinoSeenCache = new();

    public static void KinoSeenForget(long kpId)
    {
        string pre = kpId + ":";
        foreach (var k in kinoSeenCache.Keys.Where(k => k.StartsWith(pre)).ToList()) kinoSeenCache.TryRemove(k, out _);
    }

    // Явные сбросы серий, которые остаются последним действием: вычитаются из «просмотрено», пока мост не снял отметку в Кинопабе
    public static async Task<Dictionary<long, HashSet<(int, int)>>> RecentResets()
    {
        var res = new Dictionary<long, HashSet<(int, int)>>();
        try
        {
            var dump = await TlV2.DumpAsync();
            foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
            {
                // действует, пока строка остаётся последним действием (новый просмотр заменит op); возраст доставки значения не имеет
                if ((string)r["op"] != "reset") continue;
                var m = System.Text.RegularExpressions.Regex.Match((string)r["id"] ?? "", @"^tv-(\d+)-s(\d+)e(\d+)$");
                if (!m.Success) continue;
                long id = long.Parse(m.Groups[1].Value);
                if (!res.TryGetValue(id, out var set)) res[id] = set = new HashSet<(int, int)>();
                set.Add((int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
            }
        }
        catch { }
        return res;
    }

    // Первый сезон, который зритель начал (досмотренный или с прогрессом): граница отслеживания, чтобы начатый, но не законченный сезон оставался долгом
    public static async Task<Dictionary<long, int>> StartedFirst()
    {
        var res = new Dictionary<long, int>();
        try
        {
            var dump = await TlV2.DumpAsync();
            foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
            {
                // сброшенная серия — тоже начатая: зритель к сезону приступал, значит сезон входит в диапазон отслеживания
                double pos = (double?)r["position"] ?? 0, pct = (double?)r["percent"] ?? 0;
                string op = (string)r["op"];
                if (op != "reset" && op != "completed" && pos <= 0 && pct <= 0) continue;
                var m = System.Text.RegularExpressions.Regex.Match((string)r["id"] ?? "", @"^tv-(\d+)-s(\d+)e(\d+)$");
                if (!m.Success) continue;
                long id = long.Parse(m.Groups[1].Value); int s = int.Parse(m.Groups[2].Value);
                if (!res.TryGetValue(id, out int cur) || s < cur) res[id] = s;
            }
        }
        catch { }
        return res;
    }

    public static HashSet<(int, int)> CachedKinoWatchedSet(long kpId, string tok)
    {
        if (Profiles.Enabled) return new HashSet<(int, int)>();
        if (kpId <= 0 || tok == null) return null;
        string ck = kpId + ":" + tok.GetHashCode();
        return kinoSeenCache.TryGetValue(ck, out var hit) && DateTime.UtcNow - hit.at < TimeSpan.FromMinutes(10) ? hit.seen : null;
    }

    public static async Task<HashSet<(int, int)>> KinoWatchedSet(long kpId, string tok)
    {
        if (Profiles.Enabled) return new HashSet<(int, int)>();
        if (kpId <= 0 || tok == null) return null;
        string ck = kpId + ":" + tok.GetHashCode();
        if (kinoSeenCache.TryGetValue(ck, out var h) && DateTime.UtcNow - h.at < TimeSpan.FromMinutes(10)) return h.seen;
        try
        {
            var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/watching?id={kpId}", tok);
            if (code != 200) return null;
            var set = new HashSet<(int, int)>();
            foreach (var se in ((JArray)(JObject.Parse(body)["item"]?["seasons"] ?? new JArray())).Children<JObject>())
                foreach (var ep in ((JArray)(se["episodes"] ?? new JArray())).Children<JObject>())
                {
                    int st = (int?)ep["status"] ?? -1; double t = (double?)ep["time"] ?? 0, du = (double?)ep["duration"] ?? 0;
                    if (st == 1 || (du > 0 && IsDone(t, du, t / du * 100))) set.Add(((int?)se["number"] ?? 0, (int?)ep["number"] ?? 0));
                }
            kinoSeenCache[ck] = (DateTime.UtcNow, set);
            return set;
        }
        catch { return null; }
    }

    // Просмотренные серии по общей базе позиций: tmdb → множество (сезон, серия)
    public static async Task<Dictionary<long, HashSet<(int, int)>>> WatchedSets()
    {
        var res = new Dictionary<long, HashSet<(int, int)>>();
        try
        {
            var dump = Profiles.Enabled ? HomeDb.With(c=>TlV2.DumpFrom(c)) : await TlV2.DumpAsync();
            foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
            {
                if ((bool?)r["deleted"] == true) continue;
                var m = System.Text.RegularExpressions.Regex.Match((string)r["id"] ?? "", @"^tv-(\d+)-s(\d+)e(\d+)$");
                if (!m.Success) continue;
                if (!RowDone(r)) continue;
                long id = long.Parse(m.Groups[1].Value);
                if (!res.TryGetValue(id, out var set)) res[id] = set = new HashSet<(int, int)>();
                set.Add((int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)));
            }
        }
        catch { }
        return res;
    }

    // Есть ли у сериала вышедшие, но не просмотренные серии. Считаем от первого сезона, который зритель вообще начал (раньше не смотрел — не долг).
    static readonly System.Collections.Concurrent.ConcurrentDictionary<(long tmdb, int season, string lang), (DateTime at, JArray episodes)> seasonEpisodesCache = new();

    public static async Task<JArray> TmdbSeasonEpisodes(long tmdb, int season, int maxAired, string lang = "ru", System.Threading.CancellationToken ct = default)
    {
        if (tmdb <= 0 || season <= 0 || maxAired <= 0) return null;
        string l = string.IsNullOrWhiteSpace(lang) ? "ru" : lang.Trim().ToLowerInvariant();
        var key = (tmdb, season, l);
        if (seasonEpisodesCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.at < TimeSpan.FromHours(3))
            return FilterSeasonEpisodes(hit.episodes, maxAired);
        try
        {
            var d = await KpMap.TmdbRaw($"tv/{tmdb}/season/{season}?language={Uri.EscapeDataString(l)}").WaitAsync(ct);
            if (d?["episodes"] is not JArray raw || raw.Count == 0) return null;
            var all = new JArray();
            foreach (var ep in raw.Children<JObject>())
            {
                int num = (int?)ep["episode_number"] ?? 0;
                if (num <= 0) continue;
                string name = ((string)ep["name"])?.Trim();
                all.Add(new JObject
                {
                    ["number"] = num,
                    ["title"] = string.IsNullOrEmpty(name) ? $"Серия {num}" : name,
                    ["air_date"] = (string)ep["air_date"] ?? ""
                });
            }
            if (all.Count == 0) return null;
            if (seasonEpisodesCache.Count > 512)
            {
                var now = DateTime.UtcNow;
                foreach (var kv in seasonEpisodesCache.ToArray())
                    if (now - kv.Value.at >= TimeSpan.FromHours(3)) seasonEpisodesCache.TryRemove(kv.Key, out _);
                if (seasonEpisodesCache.Count > 512)
                    foreach (var kv in seasonEpisodesCache.ToArray().OrderBy(x => x.Value.at).Take(seasonEpisodesCache.Count - 384))
                        seasonEpisodesCache.TryRemove(kv.Key, out _);
            }
            seasonEpisodesCache[key] = (DateTime.UtcNow, all);
            return FilterSeasonEpisodes(all, maxAired);
        }
        catch { return null; }
    }

    static JArray FilterSeasonEpisodes(JArray all, int maxAired)
    {
        var today = DateTime.UtcNow.Date;
        var res = new JArray();
        foreach (var ep in all.Children<JObject>())
        {
            int num = (int?)ep["number"] ?? 0;
            if (num < 1 || num > maxAired) continue;
            string airDate = (string)ep["air_date"];
            if (!string.IsNullOrEmpty(airDate) && DateTime.TryParse(airDate, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var dt)
                && dt.Date > today) continue;
            res.Add(ep.DeepClone());
        }
        return res;
    }

    // null — определить не удалось (тогда сериал не скрываем).
    public static bool? HasUnseenAired(Dictionary<int, int> aired, HashSet<(int, int)> seen, int? startedFirst = null, HashSet<(int, int)> resets = null)
    {
        // явно сброшенная вышедшая серия — непросмотренная независимо от положительного набора и границы сезонов
        if (aired != null && resets != null && resets.Any(x => aired.TryGetValue(x.Item1, out int n) && x.Item2 >= 1 && x.Item2 <= n)) return true;
        if (aired == null || aired.Count == 0 || seen == null || seen.Count == 0) return null;
        int first = seen.Min(x => x.Item1);
        if (startedFirst.HasValue && startedFirst.Value > 0 && startedFirst.Value < first) first = startedFirst.Value;
        foreach (var kv in aired)
        {
            if (kv.Key < first) continue;
            for (int e = 1; e <= kv.Value; e++) if (!seen.Contains((kv.Key, e))) return true;
        }
        return false;
    }

    public static List<(int s, int e)> UnseenAiredList(Dictionary<int, int> aired, HashSet<(int, int)> seen, int? startedFirst = null, HashSet<(int, int)> resets = null)
    {
        if (aired == null || aired.Count == 0) return null;
        int first = 1;
        if (seen != null && seen.Any(x => x.Item1 > 0))
        {
            first = seen.Where(x => x.Item1 > 0).Min(x => x.Item1);
            if (startedFirst.HasValue && startedFirst.Value > 0 && startedFirst.Value < first)
                first = startedFirst.Value;
        }
        else if (startedFirst.HasValue && startedFirst.Value > 0)
        {
            first = startedFirst.Value;
        }
        var list = new List<(int s, int e)>();
        var added = new HashSet<(int s, int e)>();
        foreach (var kv in aired)
        {
            if (kv.Key <= 0 || kv.Key < first || kv.Value <= 0) continue;
            for (int e = 1; e <= kv.Value; e++)
            {
                if ((seen == null || !seen.Contains((kv.Key, e))) && added.Add((kv.Key, e)))
                    list.Add((kv.Key, e));
            }
        }
        if (resets != null)
        {
            foreach (var (rs, re) in resets)
            {
                if (rs > 0 && rs < first && aired.TryGetValue(rs, out int maxE) && re >= 1 && re <= maxE
                    && (seen == null || !seen.Contains((rs, re))) && added.Add((rs, re)))
                    list.Add((rs, re));
            }
        }
        return list;
    }

    public static int? CountUnseenAired(Dictionary<int, int> aired, HashSet<(int, int)> seen, int? startedFirst = null, HashSet<(int, int)> resets = null)
        => UnseenAiredList(aired, seen, startedFirst, resets)?.Count;

    // ---------- постоянное отслеживание сериала (не зависит от давности последнего просмотра) ----------
    static bool trackReady;
    static void TrackEnsure()
    {
        if (trackReady) return;
        HomeDb.With(c => HomeDb.Exec(c, "CREATE TABLE IF NOT EXISTS tracked (tmdb INTEGER PRIMARY KEY, at INTEGER)"));
        trackReady = true;
    }
    public static void TrackAdd(long tmdb, long at)
    {
        TrackEnsure();
        HomeDb.With(c => HomeDb.Exec(c, "INSERT INTO tracked(profile_id,tmdb,at) VALUES(@profile,@t,@a) ON CONFLICT(profile_id,tmdb) DO UPDATE SET at=MAX(at,@a)", ("@t", tmdb), ("@a", at)));
    }
    // сериал сейчас показывается в «Мои сериалы» благодаря отслеживанию (не убран вручную позже последнего просмотра)
    public static bool TrackedVisible(long tmdb)
    {
        var t = TrackList().Where(x => x.tmdb == tmdb).Select(x => (long?)x.at).FirstOrDefault();
        if (t == null) return false;
        var h = Hidden()["w_" + tmdb + "_tv"];
        return h == null || t.Value > (long)h;
    }

    public static List<(long tmdb, long at)> TrackList()
    {
        TrackEnsure();
        return HomeDb.With(c => HomeDb.Query(c, "SELECT tmdb, at FROM tracked WHERE profile_id=@profile ORDER BY at DESC").Select(r => (Convert.ToInt64(r[0]), Convert.ToInt64(r[1]))).ToList());
    }

    static readonly HashSet<string> BadLang = new() { "hi", "ta", "te", "ml", "kn", "bn", "pa", "tr", "mr", "ur", "gu" };

    // ключ сортировки новинок: позднейшая из дат — выхода или добавления на kino.pub
    static string SortKey(JObject c)
    {
        string a = DateOf(c), b = (string)c["kp_added"] ?? "";
        string key = string.CompareOrdinal(a, b) >= 0 ? a : b;
        string media = (string)c["media_type"] ?? ((c["name"] != null || c["original_name"] != null) ? "tv" : "movie");
        long? published = (long?)c["home_torrent_published_at"];
        if (published != null)
        {
            string releaseDate = DateTimeOffset.FromUnixTimeMilliseconds(published.Value).UtcDateTime.ToString("yyyy-MM-dd");
            if (string.CompareOrdinal(releaseDate, key) > 0) key = releaseDate;
            return key;
        }
        long? bump = ReleasePolicy.BumpAt(media, (long?)c["id"] ?? 0);
        if (bump != null)
        {
            string d = DateTimeOffset.FromUnixTimeMilliseconds(bump.Value).UtcDateTime.ToString("yyyy-MM-dd");
            if (string.CompareOrdinal(d, key) > 0) key = d;
        }
        return key;
    }

    static string DateOf(JObject c) => (string)c["release_date"] ?? (string)c["first_air_date"] ?? "";

    // Общие новинки: только новые релизы TMDB. Название, постер и описание не добираем из Кинопаба.
    // Индийское и турецкое по языку оригинала не показываем.
    // Аниме: мультипликация (жанр 16) японского производства. anime: null — всё, "no" — без аниме
    public static bool IsAnime(JObject c) => CardKind.IsAnime(c);

    static async Task MergeRecentTorrents(string media, Dictionary<long, JObject> cards, Func<JObject, bool> accepts)
    {
        var recent = ReleasePolicy.RecentTorrents(media);
        var lookup = recent.Where(item => !cards.ContainsKey(item.id))
            .ToDictionary(item => item.id, item => KpMap.TmdbCard(media, item.id));
        if (lookup.Count > 0)
            await Task.WhenAny(Task.WhenAll(lookup.Values), Task.Delay(TimeSpan.FromSeconds(2)));
        foreach (var (id, at) in recent)
        {
            if (!cards.TryGetValue(id, out var card))
            {
                if (!lookup.TryGetValue(id, out var pending) || !pending.IsCompletedSuccessfully) continue;
                card = pending.Result;
            }
            if (card == null || (bool?)card["adult"] == true || BadLang.Contains((string)card["original_language"] ?? "")
                || !accepts(card)) continue;
            card["home_torrent_published_at"] = at;
            cards[id] = card;
        }
    }

    public static bool IsRussianOriginal(JObject c)
    {
        if (c == null) return false;
        string lang = ((string)c["original_language"] ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(lang)) return lang == "ru";
        if (c["origin_country"] is JArray oc && oc.Any(x => { var s = ((string)x ?? "").Trim().ToUpperInvariant(); return s == "RU" || s == "SU"; }))
            return true;
        if (c["production_countries"] is JArray pc && pc.OfType<JObject>().Any(x =>
        {
            var iso = ((string)x["iso_3166_1"] ?? "").Trim().ToUpperInvariant();
            var name = ((string)x["name"] ?? "").Trim();
            return iso == "RU" || iso == "SU" || name.IndexOf("Россия", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Russia", StringComparison.OrdinalIgnoreCase) >= 0;
        })) return true;
        return false;
    }

    public static bool InNoveltyWindow(JObject c, string media, string from)
    {
        if (c == null) return false;
        if (media == "tv")
        {
            string f = (string)c["first_air_date"] ?? "";
            string l = (string)c["last_air_date"] ?? "";
            return (f.Length >= 4 && string.CompareOrdinal(f, from) >= 0) || (l.Length >= 4 && string.CompareOrdinal(l, from) >= 0);
        }
        string d = (string)c["release_date"] ?? "";
        return d.Length >= 4 && string.CompareOrdinal(d, from) >= 0;
    }

    public static bool AcceptNewRelease(JObject c, string media, string anime, string from)
    {
        if (c == null || (bool?)c["adult"] == true || BadLang.Contains((string)c["original_language"] ?? "")) return false;
        if (IsRussianOriginal(c)) return false;
        if (!InNoveltyWindow(c, media, from)) return false;
        if (anime == "no")
        {
            if (CardKind.Kind(c) != "series") return false;
            if ((c["genres_ru"] as JArray ?? new JArray()).Any(g => System.Text.RegularExpressions.Regex.IsMatch((string)g ?? "", "мульт|анимац|anime|animation", System.Text.RegularExpressions.RegexOptions.IgnoreCase)))
                return false;
        }
        return true;
    }

    public static async Task<(JArray results, int total)> NewReleases(string media, int page, string tok, string anime = null, bool requireSource = false)
    {
        page = Math.Max(1, page);
        var today = DateTime.UtcNow.Date;
        string to = today.ToString("yyyy-MM-dd");
        // The same three-year window for film/series novelties in every profile.
        string from = NoveltyFrom;
        string tmdbPath = media == "tv"
            ? $"discover/tv?language=ru&sort_by=first_air_date.desc&first_air_date.gte={from}&first_air_date.lte={to}&vote_count.gte=5{(anime=="no"?"&without_genres=16":"")}&page={page}"
            : $"discover/movie?language=ru&sort_by=primary_release_date.desc&primary_release_date.gte={from}&primary_release_date.lte={to}&vote_count.gte=10&page={page}";

        JObject tmdb = null;
        try { tmdb = await KpMap.TmdbRaw(tmdbPath); } catch { tmdb = null; }
        // A failed source must not become a successful empty page and permanently exhaust the shared pool.
        if(requireSource && tmdb?["results"] is not JArray)
            throw new HttpRequestException("catalog_source_unavailable");

        var ahead = KpFresh.Ahead(media, anime);
        var aheadIds = new HashSet<long>(ahead.Select(c => (long?)c["id"] ?? 0).Where(id => id > 0));
        var merged = new Dictionary<long, JObject>();
        if (page == 1)
            foreach (JObject c in ahead.Children<JObject>())
            {
                long id = (long?)c["id"] ?? 0;
                if (id > 0 && AcceptNewRelease(c, media, anime, from)) merged[id] = c;
            }
        if (tmdb?["results"] is JArray arr)
        {
            foreach (var r in arr.Children<JObject>())
            {
                long id = (long)r["id"];
                if (aheadIds.Contains(id) && page > 1) continue;
                r["media_type"] = media;
                if (!AcceptNewRelease(r, media, anime, from)) continue;
                long kp = KpMap.CachedKp(media, id);
                if (kp > 0) r["kp_id"] = kp;
                if (page == 1 && merged.ContainsKey(id))
                {
                    if (kp > 0) merged[id]["kp_id"] = kp;
                    if (string.IsNullOrWhiteSpace((string)merged[id]["overview"]) && !string.IsNullOrWhiteSpace((string)r["overview"]))
                        merged[id]["overview"] = r["overview"];
                    continue;
                }
                merged[id] = r;
            }
        }

        if (page == 1) await MergeRecentTorrents(media, merged, c => AcceptNewRelease(c, media, anime, from));
        var items = merged.Values.Where(c => AcceptNewRelease(c, media, anime, from)).ToList();
        items = items.OrderByDescending(SortKey, StringComparer.Ordinal).ToList();

        int tmdbPages = (int?)tmdb?["total_pages"] ?? 1;
        int total = Math.Max(1, Math.Min(500, tmdbPages));
        _ = tok;
        return (new JArray(items), total);
    }

    // Короткая страница «Лучших новинок» не прокручивается, и следующая так и не запрашивается.
    // Здесь копим уже отфильтрованные карточки и отдаём полные двадцатки; если в заданном окне их мало — окно расширяется, без повторов.
    sealed class TopPool
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly List<JObject> Items = new();
        public readonly HashSet<string> Seen = new();
        public int Next = 1, SourceTotal = 1, Span;
        public bool End;
        public readonly DateTime Created = DateTime.UtcNow;
    }
    static readonly ConcurrentDictionary<string, TopPool> TopPools = new();
    public static void InvalidateTopPools() => TopPools.Clear();

    public static async Task<(JArray results, int total)> TopNew(int page, int months, double minRate, string tok, bool sourcePage=false, bool fresh=false)
    {
        months=BestNoveltyMonths;
        page = Math.Max(1, page);
        // Public virtual pagination already packs and deduplicates the raw batches.
        // A second partial-page pager here skipped items and stalled at its 40-page cap.
        if(sourcePage){var raw=await TopSlice(page,months,minRate,tok);return(new JArray(raw.items),Math.Min(500,raw.totalPages));}
        foreach (var stale in TopPools.Where(x => DateTime.UtcNow - x.Value.Created > TimeSpan.FromMinutes(10)).ToList())
            TopPools.TryRemove(stale);
        string key = Profiles.CurrentId + "|" + months + "|" + minRate.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        if (fresh && page == 1) TopPools.TryRemove(key, out _);
        var pool = TopPools.GetOrAdd(key, _ => new TopPool { Span = months });
        await pool.Gate.WaitAsync();
        try
        {
            // Одна порция источников на запрос. Следующую страницу «Смотреть все» догружает само, без ожидания полной двадцатки.
            if (pool.Items.Count < page * 20 && !pool.End && pool.Next <= 40)
            {
                var (batch, tp) = await TopSlice(pool.Next, pool.Span, minRate, tok);
                pool.SourceTotal = Math.Max(pool.Next, tp);
                foreach (var c in batch)
                {
                    string id = ((string)c["media_type"] ?? "movie") + ":" + c["id"];
                    if (pool.Seen.Add(id)) pool.Items.Add(c);
                }
                pool.Next++;
                pool.End = pool.Next > pool.SourceTotal;
            }
            var slice = pool.Items.Skip((page - 1) * 20).Take(20).ToList();
            bool more = pool.Items.Count > page * 20 || !pool.End;
            return (new JArray(slice), more ? page + 1 : Math.Max(1, page));
        }
        finally { pool.Gate.Release(); }
    }

    // Одна страница источников: TMDB (общий рейтинг и отдельно российское производство).
    static async Task<(List<JObject> items, int totalPages)> TopSlice(int page, int months, double minRate, string tok)
    {
        page = Math.Max(1, page);
        var today = DateTime.UtcNow.Date;
        string to = today.ToString("yyyy-MM-dd");
        string gte(string f) => months > 0 ? $"&{f}.gte={today.AddMonths(-months):yyyy-MM-dd}" : "";
        string rate = minRate.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        string rateRu = Math.Max(6.5, minRate - 0.9).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
        var queries = new List<(string media, string path)>
        {
            ("movie", $"discover/movie?language=ru&sort_by=primary_release_date.desc&vote_average.gte={rate}&vote_count.gte=100&primary_release_date.lte={to}{gte("primary_release_date")}&page={page}"),
            ("tv",    $"discover/tv?language=ru&sort_by=first_air_date.desc&vote_average.gte={rate}&vote_count.gte=100&first_air_date.lte={to}{gte("first_air_date")}&page={page}"),
            ("movie", $"discover/movie?language=ru&sort_by=primary_release_date.desc&with_original_language=ru&vote_average.gte={rateRu}&vote_count.gte=25&primary_release_date.lte={to}{gte("primary_release_date")}&page={page}"),
            ("tv",    $"discover/tv?language=ru&sort_by=first_air_date.desc&with_original_language=ru&vote_average.gte={rateRu}&vote_count.gte=25&first_air_date.lte={to}{gte("first_air_date")}&page={page}"),
        };
        var tmdbTasks = queries.Select(q => Task.Run(async () => { try { return (q.media, data: await KpMap.TmdbRaw(q.path)); } catch { return (q.media, data: (JObject)null); } })).ToList();

        await Task.WhenAll(tmdbTasks);
        if(tmdbTasks.Any(t=>t.Result.data?["results"] is not JArray))throw new HttpRequestException("catalog_source_unavailable");

        var merged = new Dictionary<string, JObject>();
        int tp = 1;
        foreach (var t in tmdbTasks.Select(x => x.Result))
        {
            if (t.data?["results"] is not JArray arr) continue;
            tp = Math.Max(tp, (int?)t.data["total_pages"] ?? 1);
            foreach (var r in arr.Children<JObject>())
            {
                if ((bool?)r["adult"] == true || BadLang.Contains((string)r["original_language"] ?? "")) continue;
                if (string.IsNullOrEmpty((string)r["poster_path"])) continue;
                r["media_type"] = t.media;
                long kp = KpMap.CachedKp(t.media, (long)r["id"]);
                if (kp > 0) r["kp_id"] = kp;
                merged[t.media + ":" + (long)r["id"]] = r;
            }
        }

        // русское название и озвучка — как в остальных лентах (фильмы и сериалы проверяются вместе, не друг за другом)
        var moviesById = merged.Where(kv => kv.Key.StartsWith("movie:")).Select(kv => kv.Value).ToDictionary(c => (long)c["id"]);
        var tvsById = merged.Where(kv => kv.Key.StartsWith("tv:")).Select(kv => kv.Value).ToDictionary(c => (long)c["id"]);
        string from=today.AddMonths(-BestNoveltyMonths).ToString("yyyy-MM-dd");
        if (page == 1)
        {
            bool Rated(JObject card, string m)
            {
                if (!InNoveltyWindow(card, m, from)) return false;
                double rating = (double?)card["vote_average"] ?? 0;
                int votes = (int?)card["vote_count"] ?? 0;
                return (votes >= 100 && rating >= minRate) ||
                    ((string)card["original_language"] == "ru" && votes >= 25 && rating >= Math.Max(6.5, minRate - 0.9));
            }
            await Task.WhenAll(MergeRecentTorrents("movie", moviesById, c => Rated(c, "movie")), MergeRecentTorrents("tv", tvsById, c => Rated(c, "tv")));
        }
        var movies = new JArray(moviesById.Values);
        var tvs = new JArray(tvsById.Values);
        await Task.WhenAll(
            Availability.Filter(movies, "movie", tok, KpStore.DefaultProfile, 1500, strict: true),
            Availability.Filter(tvs, "tv", tok, KpStore.DefaultProfile, 1500, strict: true));

        var items = movies.Children<JObject>().Where(c => InNoveltyWindow(c, "movie", from))
            .Concat(tvs.Children<JObject>().Where(c => InNoveltyWindow(c, "tv", from)))
            .OrderByDescending(SortKey, StringComparer.Ordinal).ToList();
        return (items, Math.Max(1, tp));
    }

    // Одна страница TMDB на один шаг прокрутки. query — без параметра page.
    static async Task<(JArray results, int total)> DiscoverPaged(string query, string media, int page)
    {
        page = Math.Max(1, page);
        JObject data = null;
        string dateField=media=="tv"?"first_air_date":"primary_release_date";
        data = await KpMap.TmdbRaw(query + "&"+dateField+".gte="+NoveltyFrom+"&page=" + Math.Min(page, 500));
        if(data?["results"] is not JArray)throw new HttpRequestException("catalog_source_unavailable");
        var items = new List<JObject>();
        int tp = Math.Max(1, (int?)data?["total_pages"] ?? 1);
        if (data?["results"] is JArray arr)
            foreach (var x in arr.Children<JObject>())
            {
                if ((bool?)x["adult"] == true) continue;
                x["media_type"] = media;
                long kp = KpMap.CachedKp(media, (long)x["id"]);
                if (kp > 0) x["kp_id"] = kp;
                items.Add(x);
            }
        return (new JArray(items), Math.Max(1, Math.Min(500, tp)));
    }

    // «Аниме»: японские аниме-сериалы, новые (по дате выхода) впереди и дальше без конца
    public static async Task<(JArray results, int total)> AnimeList(int page)
    {
        string to = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        var result = await DiscoverPaged($"discover/tv?language=ru&sort_by=first_air_date.desc&with_genres=16&with_original_language=ja&first_air_date.lte={to}&vote_count.gte=2", "tv", page);
        if (page > 1) return result;
        var merged = result.results.Children<JObject>().ToDictionary(c => (long)c["id"]);
        await MergeRecentTorrents("tv", merged, IsAnime);
        return (new JArray(merged.Values.OrderByDescending(c => c["home_torrent_published_at"] != null ? SortKey(c) : DateOf(c),
            StringComparer.Ordinal)), result.total);
    }

    // «Аниме-фильмы»: японские полнометражные аниме, сначала новинки
    public static async Task<(JArray results, int total)> AnimeMovieList(int page)
    {
        string to = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        var result = await DiscoverPaged($"discover/movie?language=ru&sort_by=primary_release_date.desc&with_genres=16&with_original_language=ja&primary_release_date.lte={to}&vote_count.gte=2", "movie", page);
        if (page > 1) return result;
        var merged = result.results.Children<JObject>().ToDictionary(c => (long)c["id"]);
        await MergeRecentTorrents("movie", merged, IsAnime);
        return (new JArray(merged.Values.OrderByDescending(c => c["home_torrent_published_at"] != null ? SortKey(c) : DateOf(c),
            StringComparer.Ordinal)), result.total);
    }

    // «Мультфильмы»: все полнометражные мультфильмы (отечественные и зарубежные вместе), сначала новинки, дальше по убыванию даты выхода.
    // Как «Аниме» — не только свежее; японское аниме сюда не попадает (у него своя лента), мелочь без голосов отсекает порог vote_count.
    public static async Task<(JArray results, int total)> CartoonList(int page)
    {
        string to = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        var r = await DiscoverPaged($"discover/movie?language=ru&sort_by=primary_release_date.desc&with_genres=16&primary_release_date.lte={to}&vote_count.gte=8", "movie", page);
        var items = r.results.Children<JObject>()
            .Where(c => !IsAnime(c) && (bool?)c["adult"] != true && !BadLang.Contains((string)c["original_language"] ?? "")).ToList();
        return (new JArray(items), r.total);
    }

    public static async Task<(JArray results,int total)> CartoonSeriesList(int page)
    {
        string to=DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        var result=await DiscoverPaged($"discover/tv?language=ru&sort_by=first_air_date.desc&with_genres=16&first_air_date.lte={to}&vote_count.gte=3","tv",page);
        return (new JArray(result.results.Children<JObject>().Where(c=>CardKind.Kind(c)=="cartoon_series"&&(bool?)c["adult"]!=true)),result.total);
    }

    // «Русские сериалы» / «Русские фильмы»: российское производство, сначала новинки, дальше по убыванию даты выхода.
    // Из сериалов убираем ток-шоу, новости и реалити (жанры 10767, 10763, 10764).
    public static Task<(JArray results, int total)> RussianList(string media, int page)
    {
        string to = DateTime.UtcNow.Date.ToString("yyyy-MM-dd");
        string q = media == "tv"
            ? $"discover/tv?language=ru&sort_by=first_air_date.desc&with_original_language=ru&first_air_date.lte={to}&vote_count.gte=1&without_genres=10767,10763,10764"
            : $"discover/movie?language=ru&sort_by=primary_release_date.desc&with_original_language=ru&primary_release_date.lte={to}&vote_count.gte=2";
        return DiscoverPaged(q, media, page);
    }

    // Фильмы (tmdb id), по которым в общей базе позиций уже есть просмотр: начат (больше минуты) или досмотрен
    // Досмотренные фильмы (отметка не ниже 90%)
    public static async Task<HashSet<long>> MovieWatched()
    {
        var set = new HashSet<long>();
        try
        {
            var dump = await TlV2.DumpAsync();
            foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
            {
                if ((bool?)r["deleted"] == true) continue;
                string card = (string)r["card"] ?? "";
                if (!card.EndsWith("_movie")) continue;
                if (RowDone(r) && long.TryParse(card.Substring(0, card.Length - 6), out long id)) set.Add(id);
            }
        }
        catch { }
        return set;
    }

    public static async Task<HashSet<long>> MovieProgress()
    {
        var set = new HashSet<long>();
        try
        {
            var dump = await TlV2.DumpAsync();
            foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
            {
                if ((bool?)r["deleted"] == true) continue;
                string card = (string)r["card"] ?? "";
                if (!card.EndsWith("_movie")) continue;
                double pos = (double?)r["position"] ?? 0, pct = (double?)r["percent"] ?? 0;
                if ((pos > 60 || pct >= 2) && long.TryParse(card.Substring(0, card.Length - 6), out long id)) set.Add(id);
            }
        }
        catch { }
        return set;
    }

    // Библиотека Plex как штатные карточки Lampa: новые сверху; sectionKey — один раздел или null для всех
    public static async Task<(JArray results, int total)> PlexList(string sectionKey, int page, int perPage = 20)
    {
        await PlexClient.EnsureIndex();
        var all = PlexClient.All().Where(i => sectionKey == null || i.sectionKey == sectionKey).OrderByDescending(i => i.added).ToList();
        int total = Math.Max(1, (int)Math.Ceiling(all.Count / (double)perPage));
        var slice = all.Skip((Math.Max(1, page) - 1) * perPage).Take(perPage).ToList();

        var cards = await Task.WhenAll(slice.Select(async i =>
        {
            await Gate.WaitAsync();
            try
            {
                var c = await KpMap.TmdbCard(i.kind, i.tmdb);
                if (c == null) return null;
                c["local"] = "plex";
                long kp = KpMap.CachedKp(i.kind, i.tmdb);
                if (kp > 0) c["kp_id"] = kp;
                return c;
            }
            finally { Gate.Release(); }
        }));

        return (new JArray(cards.Where(c => c != null)), total);
    }

    public static JObject Hidden()
        => HomeDb.With(c =>
        {
            var o = new JObject();
            foreach (var r in HomeDb.Query(c, "SELECT k,at FROM hidden WHERE profile_id=@profile")) o[(string)r[0]] = Convert.ToInt64(r[1]);
            return o;
        });

    public static void Hide(string card)
        => HomeDb.With(c => HomeDb.Exec(c, "INSERT INTO hidden(profile_id,k,at) VALUES(@profile,@k,@a) ON CONFLICT(profile_id,k) DO UPDATE SET at=@a",
            ("@k", card), ("@a", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));

    // снять отметку «скрыто» (когда тайтл снова добавляют в «Я смотрю» вручную)
    public static void Unhide(string card)
        => HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM hidden WHERE profile_id=@profile AND k=@k", ("@k", card)));

    // mode: continue | history
    public static async Task<(JArray results, int total)> List(string mode, int page, int perPage = 20, string onlyMedia = null)
    {
        var dump = await TlV2.DumpAsync();
        var byCard = new Dictionary<string, Entry>();

        foreach (var r in ((JArray)dump["rows"]).Children<JObject>())
        {
            if ((bool?)r["deleted"] == true) continue;
            string card = (string)r["card"];
            if (card == null) continue;
            var p = card.Split('_');
            if (p.Length != 2 || (p[1] != "movie" && p[1] != "tv") || !long.TryParse(p[0], out long tmdb) || tmdb <= 0) continue;

            long at = (long?)r["watched_at"] ?? 0;
            double pct = (double?)r["percent"] ?? 0;
            double pos = (double?)r["position"] ?? 0;
            if (pct <= 0 && pos <= 1) continue;

            if (!byCard.TryGetValue(card, out var e))
                byCard[card] = e = new Entry { Tmdb = tmdb, Media = p[1] };
            string ev = (string)r["event"];
            // при равном времени порядок обхода строк не должен решать исход: сравниваем пару (u,event)
            if (at > e.LastAt || (at == e.LastAt && TlV2.CmpPair(at, ev, e.LastAt, e.LastEv) >= 0)) { e.LastAt = at; e.LastPct = pct; e.LastPos = pos; e.LastDone = RowDone(r); e.LastEv = ev; }
        }

        IEnumerable<Entry> all = byCard.Values.OrderByDescending(e => e.LastAt);
        if (onlyMedia != null) all = all.Where(e => e.Media == onlyMedia);          // тип отбираем до пагинации, иначе первая страница может оказаться пустой

        if (mode == "continue")
        {
            long cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - 45L * 24 * 3600 * 1000;
            // фильм — пока не досмотрен; сериал — если недавно смотрели (следующая серия ждёт)
            var hid = Hidden();
            all = all.Where(e => e.LastAt >= cutoff && (e.Media == "tv" || ((e.LastPos >= 30 || e.LastPct >= 1) && !e.LastDone)))
                     .Where(e => { var k = e.Tmdb + "_" + e.Media; return hid[k] == null || e.LastAt > (long)hid[k]; });
        }

        var list = all.ToList();
        int total = Math.Max(1, (int)Math.Ceiling(list.Count / (double)perPage));
        var slice = list.Skip((Math.Max(1, page) - 1) * perPage).Take(perPage).ToList();

        var cards = await Task.WhenAll(slice.Select(async e =>
        {
            await Gate.WaitAsync();
            try
            {
                var c = await KpMap.TmdbCard(e.Media, e.Tmdb);
                if (c == null) return null;
                long kp = KpMap.CachedKp(e.Media, e.Tmdb);
                if (kp > 0) c["kp_id"] = kp;
                c["watch_pct"] = e.LastPct;
                c["watch_at"] = e.LastAt;
                return c;
            }
            finally { Gate.Release(); }
        }));

        return (new JArray(cards.Where(c => c != null)), total);
    }
}

// Свежие позиции Кинопаба не заменяют ленту TMDB. За один заход — одна страница и не больше
// шести ещё не сопоставленных карточек, с паузой 5 секунд. Следующий заход через несколько часов.
public static class KpFresh
{
    const int PauseSec = 5;
    const int DetailCap = 6;
    const int PageCap = 2;
    static readonly SemaphoreSlim Gate = new(1, 1);
    static int walking;
    static int cursor;
    static DateTime next = DateTime.MinValue;
    static readonly ConcurrentDictionary<string, JArray> pages = new();

    public static void Nudge() { if (next > DateTime.UtcNow) next = DateTime.UtcNow; }

    public static void Ensure(string profile)
    {
        if (string.IsNullOrEmpty(profile) || DateTime.UtcNow < next) return;
        if (DeviceStore.AwakeKpProfiles().Count == 0) return;
        if (Interlocked.CompareExchange(ref walking, 1, 0) != 0) return;
        _ = Task.Run(async () =>
        {
            try { await Step(profile); }
            finally { Interlocked.Exchange(ref walking, 0); }
        });
    }

    public static JArray Ahead(string media, string anime)
    {
        string type = media == "tv" ? "serial" : "movie";
        var cards = new JArray();
        var seen = new HashSet<long>();
        foreach (var kv in pages)
        {
            if (!kv.Key.StartsWith(type + ":", StringComparison.Ordinal)) continue;
            foreach (var it in kv.Value.Children<JObject>())
            {
                long id = (long?)it["id"] ?? 0;
                if (id <= 0 || !seen.Add(id)) continue;
                var card = KpMap.CardForKp(id);
                if (card == null) continue;
                if (anime == "no" && KpUnified.IsAnime(card)) continue;
                card["kp_id"] = id;
                card["kp_type"] = (string)it["type"];
                card["media_type"] = media == "tv" ? "tv" : "movie";
                string plot = (string)it["plot"];
                if (string.IsNullOrWhiteSpace((string)card["overview"]) && !string.IsNullOrWhiteSpace(plot))
                    card["overview"] = plot;
                cards.Add(card);
            }
        }
        return cards;
    }

    static async Task Step(string profile)
    {
        await Gate.WaitAsync();
        try
        {
            if (DeviceStore.AwakeKpProfiles().Count == 0) { next = DateTime.UtcNow.AddMinutes(30); return; }
            string tok = await KpStore.Token(profile);
            if (tok == null) { next = DateTime.UtcNow.AddHours(1); return; }
            string[] order = { "movie:1", "serial:1", "movie:2", "serial:2" };
            string key = order[cursor % order.Length];
            cursor++;
            var parts = key.Split(':');
            string type = parts[0];
            int page = int.Parse(parts[1]);
            if (page > PageCap) { next = DateTime.UtcNow.AddHours(8); return; }
            if (!pages.ContainsKey(key))
            {
                var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/items/fresh?type={type}&perpage=20&page={page}", tok, null, profile);
                if (code == 409) { cursor--; next = DateTime.UtcNow.AddMinutes(30); return; }
                if (code != 200 || string.IsNullOrEmpty(body)) { next = DateTime.UtcNow.AddHours(3); return; }
                var doc = JObject.Parse(body);
                pages[key] = doc["items"] as JArray ?? new JArray();
            }
            int details = 0;
            foreach (var it in pages[key].Children<JObject>())
            {
                long id = (long?)it["id"] ?? 0;
                if (id <= 0 || KpMap.Settled(id)) continue;
                if (details >= DetailCap) break;
                if (details > 0) await Task.Delay(TimeSpan.FromSeconds(PauseSec));
                details++;
                try { await KpMap.ToTmdbCard(it, tok, profile); } catch { }
                if (!KpMap.Settled(id)) { cursor--; next = DateTime.UtcNow.AddMinutes(30); return; }
                KpBridge.TouchLists();
            }
            await FillOnePlot(tok, profile, pages[key]);
            bool round = cursor % order.Length == 0;
            next = DateTime.UtcNow.AddHours(round ? 8 : 3);
        }
        catch { next = DateTime.UtcNow.AddMinutes(30); }
        finally { Gate.Release(); }
    }

    static async Task FillOnePlot(string tok, string profile, JArray items)
    {
        long.TryParse(HomeDb.Get("kp_plot_at"), out long at);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (at > 0 && now - at < 3 * 3600) return;
        foreach (var it in items.Children<JObject>())
        {
            long id = (long?)it["id"] ?? 0;
            var card = KpMap.CardForKp(id);
            if (card == null || !string.IsNullOrWhiteSpace((string)card["overview"]) || !string.IsNullOrWhiteSpace((string)it["plot"])) continue;
            HomeDb.Set("kp_plot_at", now.ToString());
            try
            {
                var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/items/{id}", tok, null, profile);
                if (code != 200) return;
                string plot = (string)JObject.Parse(body)["item"]?["plot"];
                if (!string.IsNullOrWhiteSpace(plot)) it["plot"] = plot;
            }
            catch { }
            return;
        }
    }
}
