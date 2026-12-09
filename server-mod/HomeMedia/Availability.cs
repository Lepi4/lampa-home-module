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
    static readonly SemaphoreSlim gate = new(6, 6);
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(12) };
    static readonly object saveLock = new();

    class AEntry { public bool ok; public long at; }

    static readonly Regex reCyr = new("[А-Яа-яЁё]", RegexOptions.Compiled);
    static readonly Regex reCjk = new("[぀-ヿ㐀-鿿가-힯]", RegexOptions.Compiled);

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    static bool Fresh(AEntry e) => Now - e.at < (e.ok ? 12 * 3600 : 3 * 3600);

    static string CacheKey(string media, long id, string profileId)
    {
        var p = Profiles.Get(profileId);
        long rev = (long?)p?["policy_rev"] ?? 0;
        return media + ":" + id + ":" + profileId + ":" + rev;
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
        if ((bool?)c["kp_legacy"] == true) return true;      // тайтл из самого Кинопаба: он по определению доступен
        string t = (string)c["title"] ?? (string)c["name"] ?? "";
        if ((string)c["original_language"] == "ru") return true;
        return reCyr.IsMatch(t);
    }

    // Проверка тайтла в kino.pub дорогая (до шести запросов), поэтому не больше 12 проверок в минуту на весь сервер.
    // Что не успели проверить, показываем как есть: оно докатится при следующих открытиях и запомнится в карте.
    static readonly object rl = new();
    static readonly Queue<long> lookups = new();
    static bool TakeLookup()
    {
        lock (rl)
        {
            long now = Now;
            while (lookups.Count > 0 && now - lookups.Peek() > 60) lookups.Dequeue();
            if (lookups.Count >= 12) return false;
            lookups.Enqueue(now);
            return true;
        }
    }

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
    static async Task<bool?> TorrentRu(JObject c, string profileId)
    {
        string ru = (string)c["title"] ?? (string)c["name"] ?? "";
        string orig = (string)c["original_title"] ?? (string)c["original_name"] ?? "";
        var queries = new[] { ru, orig }.Where(q => !string.IsNullOrWhiteSpace(q) && !reCjk.IsMatch(q)).Distinct().ToList();
        bool ruOrig = (string)c["original_language"] == "ru";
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
                if (ReleasePolicy.BlockedQuality(r, profileId)) continue;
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

    static async Task<bool> Check(JObject c, string media, string tok, string prof, string profileId)
    {
        long id = (long?)c["id"] ?? 0;
        string key = CacheKey(media, id, profileId);
        if (cache.TryGetValue(key, out var hit) && Fresh(hit)) return hit.ok;

        await gate.WaitAsync();
        try
        {
            bool ok = false, unknown = false;
            // есть в вашей библиотеке Plex — показываем
            try
            {
                if (PlexClient.Ready())
                {
                    await PlexClient.EnsureIndex();
                    if (PlexClient.All().Any(i => i.kind == media && i.tmdb == id)) { cache[key] = new AEntry { ok = true, at = Now }; return true; }
                }
            }
            catch { }

            // 1) уже сопоставлен с kino.pub — показываем сразу, без запросов
            long kp = (long?)c["kp_id"] ?? KpMap.CachedKp(media, id);
            if (kp > 0 && tok != null) ok = true;

            // 2) раздачи JacRed (все трекеры сразу: rutracker, rutor, kinozal, nnmclub, megapeer, bitru, lostfilm, baibako,
            //    torrentby, hdrezka, selezen, animelayer, anilibria, anifilm) — локальный запрос, дешёвый
            if (!await JacredAlive()) unknown = !ok;
            else
            {
                try
                {
                    var torrent = await TorrentRu(c, profileId);
                    ok |= torrent == true;
                    unknown = !ok && torrent == null;
                }
                catch { unknown = !ok; }
            }

            // 3) нигде не нашли — спрашиваем kino.pub (дорого, поэтому в пределах лимита; результат запоминается в карте)
            if (!ok && !KpMap.IsKnown(media, id) && tok != null)
            {
                if (TakeLookup())
                {
                    try
                    {
                        kp = await KpMap.LookupKp(media, id, prof);
                        if (kp > 0) { ok = true; unknown = false; }
                        else if (!KpMap.IsKnown(media, id)) unknown = true;   // не удалось выяснить — не считаем «нет»
                    }
                    catch { unknown = true; }
                }
                else unknown = true;
            }
            if (!ok && unknown) return true;   // данных нет (источник не ответил / лимит) — не прячем и не запоминаем
            cache[key] = new AEntry { ok = ok, at = Now };
            return ok;
        }
        finally { gate.Release(); }
    }

    // Убирает из списка карточки без русского названия и без русской озвучки. budgetMs — сколько ждём проверку.
    public static async Task Filter(JArray cards, string media, string tok, string prof, int budgetMs = 2200)
    {
        string profileId = Profiles.CurrentId;
        try
        {
            foreach (var c in cards.Children<JObject>().Where(x => !HasRu(x)).ToList()) c.Remove();

            var list = cards.Children<JObject>().Where(x => (long?)x["id"] > 0).ToList();
            var resolved = new ConcurrentDictionary<long, bool>();
            var tasks = list.Select(async c =>
            {
                try { resolved[(long)c["id"]] = await Check(c, media, tok, prof, profileId); } catch { }
            }).ToList();

            await Task.WhenAny(Task.WhenAll(tasks), Task.Delay(budgetMs));
            foreach (var c in list)
                if (resolved.TryGetValue((long)c["id"], out bool ok) && !ok) c.Remove();

            _ = Task.WhenAll(tasks).ContinueWith(_ => Save());
        }
        catch { }
    }
}
