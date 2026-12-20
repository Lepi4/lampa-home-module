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
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Единая карта тайтлов: карточка Lampa (TMDB id + тип) <-> элемент kino.pub.
// Кеш лежит в database/kp_map.json и общий для всех клиентов.
public static class KpMap
{
    static readonly string path = Path.Combine(Directory.GetCurrentDirectory(), "database", "kp_map.json");
    static readonly object fileLock = new();
    static JObject db;
    static readonly HttpClient Loop = new() { Timeout = TimeSpan.FromSeconds(25) };
    static readonly SemaphoreSlim Gate = new(8, 8);

    const long NegativeTtl = 12 * 3600;

    static string TmdbBase => "http://127.0.0.1:9118/tmdb/api/3";
    static string TmdbKey => (string)KpStore.Load()["tmdb_key"] ?? "4ef0d7355d9ffb5151e987764708ce96";

    static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    static JObject Db()
    {
        lock (fileLock)
        {
            if (db != null) return db;
            try { if (File.Exists(path)) db = JObject.Parse(File.ReadAllText(path)); } catch { }
            db ??= new JObject();
            db["kp2t"] ??= new JObject();   // "<kp id>" -> { t, m, card, at }
            db["t2kp"] ??= new JObject();   // "movie:603" -> { kp, at }
            return db;
        }
    }

    static void Save() => Persist.Later(path, () => { lock (fileLock) return Db().ToString(Formatting.None); });

    public static string MediaOf(string kpType)
        => kpType == "serial" || kpType == "docuserial" || kpType == "tvshow" ? "tv" : "movie";

    internal static async Task<JObject> Tmdb(string pathAndQuery, HttpClient client = null)
    {
        string sep = pathAndQuery.Contains('?') ? "&" : "?";
        string json = await (client ?? Loop).GetStringAsync($"{TmdbBase}/{pathAndQuery}{sep}api_key={TmdbKey}");
        return JObject.Parse(json);
    }

    // Элемент kino.pub -> карточка TMDB (формат результата списков TMDB) + kp_* поля. null, если соответствия нет.
    public static async Task<JObject> ToTmdbCard(JObject kp, string tok = null, string profile = null)
    {
        string kpId = (string)kp["id"];
        string media = MediaOf((string)kp["type"]);
        JObject card = null;

        var hit = Db()["kp2t"][kpId] as JObject;
        if (hit != null)
        {
            if ((long?)hit["t"] > 0 && hit["card"] is JObject cached)
                card = (JObject)cached.DeepClone();
            else if ((long?)hit["t"] == 0 && Now() - (long)(hit["at"] ?? 0) < NegativeTtl)
                return null;
        }

        if (card == null)
        {
            long? imdb = (long?)kp["imdb"];

            // у сокращённых записей («Я смотрю», новинки) IMDb нет — дозапрашиваем полную запись
            if ((imdb == null || imdb == 0) && tok != null)
            {
                try
                {
                    var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/items/{kpId}", tok, null, profile);
                    if (code != 200) return null;
                    KpItemStore.Remember(body);
                    var item = JObject.Parse(body)["item"] as JObject;
                    imdb = (long?)item?["imdb"];
                    if (string.IsNullOrWhiteSpace((string)kp["plot"])) kp["plot"] = (string)item?["plot"];
                }
                catch { return null; }
            }

            if (imdb == null || imdb == 0) return Remember(kpId, null, media, null);

            try
            {
                var f = await Tmdb($"find/tt{imdb:D7}?external_source=imdb_id&language=ru");
                var arr = (JArray)f[media == "tv" ? "tv_results" : "movie_results"];
                var first = arr?.FirstOrDefault() as JObject;
                if (first == null) return Remember(kpId, null, media, null);
                first["media_type"] = media;
                Remember(kpId, (long)first["id"], media, first);

                // обратная связь тоже запоминаем
                var t2 = (JObject)Db()["t2kp"];
                t2[$"{media}:{(long)first["id"]}"] = new JObject { ["kp"] = long.Parse(kpId), ["at"] = Now() };
                Save();
                card = (JObject)first.DeepClone();
            }
            catch { return null; }
        }

        card["kp_id"] = long.Parse(kpId);
        card["kp_type"] = (string)kp["type"];
        if (string.IsNullOrWhiteSpace((string)card["overview"]) && !string.IsNullOrWhiteSpace((string)kp["plot"]))
            card["overview"] = (string)kp["plot"];
        if (kp["new"] != null) card["kp_new"] = kp["new"];
        if (kp["subscribed"] != null) card["kp_subscribed"] = kp["subscribed"];
        return card;
    }

    static JObject Remember(string kpId, long? tmdbId, string media, JObject card)
    {
        lock (fileLock)
        {
            Db()["kp2t"][kpId] = new JObject { ["t"] = tmdbId ?? 0, ["m"] = media, ["card"] = card, ["at"] = Now() };
        }
        Save();
        return null;
    }

    // Карточка TMDB (формат списков) по id, с кешем на 7 суток
    public static async Task<JObject> TmdbCard(string media, long tmdbId)
    {
        string key = $"{media}:{tmdbId}";
        JObject previous = null;
        bool fresh = false;
        lock (fileLock) {
            var cache = (JObject)(Db()["cards"] ??= new JObject());
            if (cache[key] is JObject hit && hit["card"] is JObject cc) {
                previous = (JObject)cc.DeepClone();
                fresh = Now() - (long)(hit["at"] ?? 0) < (media=="tv"?3600:7L*24*3600);
            }
        }
        if (fresh) return CardKind.Annotate(previous);
        var work = KinoListWork<JObject>.Start("tmdb-card|"+key, async () => {
            try {
                var d = await Tmdb($"{media}/{tmdbId}?language=ru");
                if ((long?)d["id"] != tmdbId) return null;
                d["media_type"] = media;
                if (d["genres"] is JArray gs) d["genre_ids"] = new JArray(gs.Select(g => g["id"]));
                lock (fileLock) ((JObject)(Db()["cards"] ??= new JObject()))[key] = new JObject { ["card"] = d, ["at"] = Now() };
                Save();
                return d;
            }
            catch { return null; }
        });
        // A known card is immediately useful; background refresh never contains
        // personal progress, and the response still passes the current policy.
        if (previous != null) {
            var stale = CardKind.Annotate(previous);
            stale["home_metadata_stale"] = true;
            return stale;
        }
        return CardKind.Annotate(await work);
    }

    public static Task<JObject> TmdbRaw(string pathAndQuery) => Tmdb(pathAndQuery);

    public static long CachedKp(string media, long tmdbId)
        => (long)((Db()["t2kp"][$"{media}:{tmdbId}"] as JObject)?["kp"] ?? 0);

    internal static string CachedMediaForCapture(long item, long tmdb, string media)
    {
        if (item is < 1 or > 999999999) return null;
        if (tmdb > 0)
            return (media is "movie" or "tv") && CachedKp(media, tmdb) == item ? media : null;
        var link = Db()["kp2t"][item.ToString()] as JObject;
        string kind = (string)link?["m"];
        long id = (long?)link?["t"] ?? 0;
        if (id <= 0 || kind is not ("movie" or "tv") || (media != null && media != kind))
            return null;
        return CachedKp(kind, id) == item ? kind : null;
    }

    internal static long RememberCaptureMatch(long tmdb, string media, long item, JObject card)
    {
        if (item is < 1 or > 999999999) return 0;
        lock (fileLock)
        {
            long existing = CachedKp(media, tmdb);
            if (existing > 0) return existing;
            var reverse = Db()["kp2t"];
            var prior = reverse[item.ToString()] as JObject;
            long previousTmdb = (long?)prior?["t"] ?? 0;
            if (previousTmdb > 0 && (previousTmdb != tmdb || (string)prior["m"] != media))
                return 0;
            Db()["t2kp"][$"{media}:{tmdb}"] = new JObject { ["kp"] = item, ["at"] = Now() };
            reverse[item.ToString()] = new JObject { ["t"] = tmdb, ["m"] = media, ["card"] = card.DeepClone(), ["at"] = Now() };
        }
        Save();
        HomeDb.RecordSyncEntity($"map:{media}:{tmdb}");
        return item;
    }

    public static List<string> ExportAllMapKeys()
    {
        lock (fileLock)
        {
            var keys = new List<string>();
            if (Db()["t2kp"] is not JObject t2kp) return keys;
            foreach (var p in t2kp.Properties())
            {
                if (p.Value is JObject o && (long)(o["kp"] ?? 0) is >= 1 and <= 999999999)
                    keys.Add("map:" + p.Name);
            }
            return keys;
        }
    }

    public static JArray ExportSyncedMaps(IEnumerable<string> mapKeys)
    {
        var arr = new JArray();
        lock (fileLock)
        {
            if (Db()["t2kp"] is not JObject t2kp) return arr;
            foreach (var raw in mapKeys)
            {
                string key = raw.StartsWith("map:", StringComparison.Ordinal) ? raw.Substring(4) : raw;
                var parts = key.Split(':');
                if (parts.Length != 2 || (parts[0] != "movie" && parts[0] != "tv") || !long.TryParse(parts[1], out long tmdb) || tmdb <= 0) continue;
                if (t2kp[key] is not JObject o) continue;
                long kp = (long)(o["kp"] ?? 0);
                if (kp is < 1 or > 999999999) continue;
                int rev = Math.Max(1, (int)(o["rev"] ?? 1));
                arr.Add(new JObject { ["m"] = parts[0], ["t"] = tmdb, ["kp"] = kp, ["rev"] = rev });
            }
        }
        return arr;
    }

    public static void ImportSyncedMaps(JArray maps, out int applied)
    {
        applied = 0;
        if (maps == null || maps.Count == 0) return;
        int n = 0;
        lock (fileLock)
        {
            var t2kp = (JObject)Db()["t2kp"];
            var kp2t = (JObject)Db()["kp2t"];
            foreach (var m in maps.Children<JObject>())
            {
                string media = (string)m["m"];
                long tmdb = (long?)m["t"] ?? 0;
                long kp = (long?)m["kp"] ?? 0;
                int rev = Math.Max(1, (int?)m["rev"] ?? 1);
                if ((media != "movie" && media != "tv") || tmdb <= 0 || kp is < 1 or > 999999999) continue;
                string key = $"{media}:{tmdb}";
                if (t2kp[key] is JObject cur)
                {
                    long curKp = (long)(cur["kp"] ?? 0);
                    int curRev = Math.Max(1, (int)(cur["rev"] ?? 1));
                    if (curKp == kp && rev <= curRev) continue;
                    if (curKp > 0 && curKp != kp && rev <= curRev) continue;
                }
                if (kp2t[kp.ToString()] is JObject prior)
                {
                    long pt = (long?)prior["t"] ?? 0;
                    string pm = (string)prior["m"];
                    if (pt > 0 && (pt != tmdb || pm != media))
                    {
                        if (rev <= 1) continue;
                        string oldKey = $"{pm}:{pt}";
                        if (t2kp[oldKey] is JObject oldCur && (long)(oldCur["kp"] ?? 0) == kp)
                            t2kp.Remove(oldKey);
                    }
                }
                t2kp[key] = new JObject { ["kp"] = kp, ["at"] = Now(), ["rev"] = rev };
                if (kp2t[kp.ToString()] is JObject exRev && (long?)exRev["t"] == tmdb && (string)exRev["m"] == media && exRev["card"] != null)
                {
                    exRev["at"] = Now();
                }
                else
                {
                    kp2t[kp.ToString()] = new JObject { ["t"] = tmdb, ["m"] = media, ["at"] = Now() };
                }
                n++;
            }
        }
        applied = n;
        if (n > 0) Save();
    }

    internal static void RememberCaptureMissing(long tmdb, string media)
    {
        if (tmdb <= 0) return;
        lock (fileLock)
        {
            if (CachedKp(media, tmdb) > 0) return;
            Db()["t2kp"][$"{media}:{tmdb}"] = new JObject { ["kp"] = 0, ["confirmed"] = true, ["at"] = Now() };
        }
        Save();
    }

    public static bool IsKnown(string media, long tmdbId)
    {
        var c = Db()["t2kp"][$"{media}:{tmdbId}"] as JObject;
        if (c == null) return false;
        return (long)(c["kp"] ?? 0) > 0 || ConfirmedMissing(c);
    }

    static bool ConfirmedMissing(JObject c)
        => (bool?)c["confirmed"] == true && Now() - (long)(c["at"] ?? 0) < NegativeTtl;

    // Отрицательное соответствие старше часа можно спросить снова. Найденный id не трогаем.
    public static void ReopenNegative(string media, long tmdbId, long maxAgeSec = 3600)
    {
        lock (fileLock)
        {
            var map = (JObject)Db()["t2kp"];
            string key = $"{media}:{tmdbId}";
            if (map[key] is not JObject c || (long)(c["kp"] ?? 0) > 0) return;
            if (Now() - (long)(c["at"] ?? 0) < maxAgeSec) return;
            map.Remove(key);
        }
        Save();
    }

    // Соответствие уже искали: карточка есть или Кинопаб не сопоставился с TMDB.
    public static bool Settled(long kpId)
    {
        if (kpId <= 0) return true;
        return Db()["kp2t"][kpId.ToString()] is JObject;
    }

    // Закешированная карточка TMDB для элемента kino.pub (без сетевых запросов)
    public static JObject CardForKp(long kpId)
    {
        var h = Db()["kp2t"][kpId.ToString()] as JObject;
        if (h != null && (long?)h["t"] > 0 && h["card"] is JObject c) return (JObject)c.DeepClone();
        return null;
    }

    internal static long TmdbForKp(long kpId, string expectedMedia = null)
    {
        if (kpId <= 0) return 0;
        var h = Db()["kp2t"][kpId.ToString()] as JObject;
        if (h == null) return 0;
        long tid = (long?)h["t"] ?? 0;
        string m = (string)h["m"];
        if (tid <= 0 || m is not ("movie" or "tv")) return 0;
        if (expectedMedia != null && m != expectedMedia) return 0;
        return tid;
    }

    // Карточка TMDB -> id в kino.pub. 0 — в Кинопаб нет (результат тоже кешируется).
    public static async Task<long> LookupKp(string media, long tmdbId, string profile)
        => await LookupKpResult(media, tmdbId, profile) ?? 0;

    internal static async Task<long?> LookupKpResult(string media, long tmdbId, string profile)
    {
        if (KpBrowser.CaptureCardMode)
        {
            var configured = KpBrowser.CaptureCard;
            return media == (KpBrowser.CaptureSeries ? "tv" : "movie") && configured?.Tmdb == tmdbId ? configured.Value.KinoPub : 0;
        }
        string key = $"{media}:{tmdbId}";
        var cur = Db()["t2kp"][key] as JObject;
        if (cur != null)
        {
            long kp = (long)(cur["kp"] ?? 0);
            if (kp > 0) return kp;
            if (ConfirmedMissing(cur)) return 0;
        }
        if (KpBrowser.CaptureMappedCatalog) return null;

        long found = 0;
        if (!await Gate.WaitAsync(TimeSpan.FromSeconds(2))) return null;
        try
        {
            var ext = await Tmdb($"{media}/{tmdbId}/external_ids");
            string imdb = (string)ext["imdb_id"];
            if (!string.IsNullOrEmpty(imdb) && long.TryParse(imdb.Replace("tt", ""), out long num))
            {
                string tok = await KpStore.Token(profile);
                if (tok == null) return null;
                {
                    var en = await Tmdb($"{media}/{tmdbId}?language=en-US");
                    var ru = await Tmdb($"{media}/{tmdbId}?language=ru");
                    var queries = new[]
                    {
                        (string)en[media == "tv" ? "original_name" : "original_title"],
                        (string)en[media == "tv" ? "name" : "title"],
                        (string)ru[media == "tv" ? "name" : "title"],
                    }.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().ToList();

                    if (queries.Count == 0) return null;
                    bool incomplete = false;
                    foreach (string q in queries)
                    {
                        var (code, body) = await KpStore.Send(HttpMethod.Get,
                            $"{KpStore.Api}/v1/items/search?q={Uri.EscapeDataString(q)}", tok, null, profile);
                        if (code != 200 || JObject.Parse(body)["items"] is not JArray items)
                        {
                            incomplete = true;
                            continue;
                        }
                        var m = items.FirstOrDefault(i => (long?)i["imdb"] == num && MediaOf((string)i["type"]) == media);
                        if (m != null) { found = (long)m["id"]; break; }
                    }
                    if (found == 0 && incomplete) return null;
                }
            }
        }
        catch { return null; }
        finally { Gate.Release(); }

        lock (fileLock)
        {
            long existing = (long?)Db()["t2kp"][key]?["kp"] ?? 0;
            if (found == 0 && existing > 0) return existing;
            Db()["t2kp"][key] = new JObject { ["kp"] = found, ["at"] = Now(), ["confirmed"] = found == 0 };
        }
        Save();
        return found;
    }

    // Узнать карточку для списка kino.pub параллельно, не более 8 запросов к TMDB одновременно
    public static async Task<JObject[]> ToTmdbCards(IEnumerable<JObject> items, string tok = null)
    {
        var tasks = items.Select(async it =>
        {
            await Gate.WaitAsync();
            try { return await ToTmdbCard(it, tok); }
            finally { Gate.Release(); }
        }).ToList();
        return await Task.WhenAll(tasks);
    }
}

// Последние удачные ответы kino.pub для списков «Я смотрю»: пока сервис недоступен, показываем их (до 3 суток)
static class StaleCache
{
    static readonly string path = System.IO.Path.Combine(System.IO.Directory.GetCurrentDirectory(), "database", "kp_stale.json");
    static readonly object fl = new();
    static JObject mem;

    static JObject Mem()
    {
        if (mem != null) return mem;
        try { if (System.IO.File.Exists(path)) mem = JObject.Parse(System.IO.File.ReadAllText(path)); } catch { }
        return mem ??= new JObject();
    }

    public static void Put(string key, string body)
    {
        lock (fl)
        {
            Mem()[key] = new JObject { ["at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ["body"] = body };
        }
        Persist.Later(path, () => { lock (fl) return Mem().ToString(); }, 10000);
    }

    public static string Get(string key)
    {
        lock (fl)
        {
            if (Mem()[key] is not JObject e) return null;
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (long)e["at"] < 3 * 24 * 3600 ? (string)e["body"] : null;
        }
    }
}

// BEGIN KINO_LIST_BUDGET
// Общая работа переживает таймаут отдельного экрана и наполняет существующие кэши.
// Пока она выполняется, другой экран не запускает тот же запрос повторно.
internal static class KinoListWork<T>
{
    static readonly object gate = new object();
    static readonly Dictionary<string, Lazy<Task<T>>> running = new Dictionary<string, Lazy<Task<T>>>();

    public static Task<T> Start(string key, Func<Task<T>> load)
    {
        Lazy<Task<T>> shared;
        bool created = false;
        lock (gate)
        {
            if (!running.TryGetValue(key, out shared))
            {
                shared = new Lazy<Task<T>>(async () => await load().ConfigureAwait(false));
                running[key] = shared;
                created = true;
            }
        }
        var task = shared.Value;
        if (created)
            task.ContinueWith(done =>
            {
                // Наблюдаем и ошибку фоновой работы, чей экран уже перестал ждать.
                var observed = done.Exception;
                lock (gate)
                {
                    Lazy<Task<T>> current;
                    if (running.TryGetValue(key, out current) && ReferenceEquals(current, shared)) running.Remove(key);
                }
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }
}

internal sealed class KinoListBudget
{
    readonly System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
    readonly TimeSpan timeout;
    readonly CancellationToken aborted;
    public bool Unavailable { get; private set; }

    public KinoListBudget(TimeSpan timeout, CancellationToken aborted)
    {
        this.timeout = timeout;
        this.aborted = aborted;
    }

    public void MarkUnavailable() { Unavailable = true; }

    public async Task<T> Read<T>(string key, Func<Task<T>> load, Func<T> fallback)
    {
        aborted.ThrowIfCancellationRequested();
        var left = timeout - elapsed.Elapsed;
        if (left <= TimeSpan.Zero) { Unavailable = true; return fallback(); }
        try
        {
            var work = KinoListWork<T>.Start(key, load);
            using (var delayCancel = CancellationTokenSource.CreateLinkedTokenSource(aborted))
            {
                var delay = Task.Delay(left, delayCancel.Token);
                var finished = await Task.WhenAny(work, delay).ConfigureAwait(false);
                aborted.ThrowIfCancellationRequested();
                if (finished != work) { Unavailable = true; return fallback(); }
                delayCancel.Cancel();
                return await work.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (aborted.IsCancellationRequested) { throw; }
        catch (Exception) { Unavailable = true; return fallback(); }
    }
}
// END KINO_LIST_BUDGET

[ProfileResult]
public class KinoPubCardsController : BaseController
{
    static ActionResult Json(object o, int code = 200) => new ContentResult
    {
        Content = o is string s ? s : JsonConvert.SerializeObject(CardKind.Payload(o)),
        ContentType = "application/json; charset=utf-8",
        StatusCode = code
    };

    string Prof() => KpStore.ResolveProfile(Request.Headers["X-KP-Profile"].FirstOrDefault() ?? Request.Query["profile"].FirstOrDefault());

    async Task<(JArray items, int page, int total)> Fetch(string tok, string mode, int page, KinoListBudget budget = null)
    {
        // резервный ответ принадлежит профилю и поколению аккаунта; записи без принадлежности (прежний формат ключей) не используются
        string sk = Prof() + "|" + (KpStore.AcctGen(Prof()) ?? "-") + "|";
        async Task<JObject> Get(string p)
        {
            async Task<JObject> Load()
            {
                var (code, body) = await KpStore.Send(HttpMethod.Get, $"{KpStore.Api}/v1/{p}", tok, null, Prof());
                if (code != 200) throw new HttpRequestException("kino.pub HTTP " + code);
                var value = JObject.Parse(body);
                StaleCache.Put(sk + p, body);
                return value;
            }
            JObject Cached()
            {
                var stale = StaleCache.Get(sk + p);
                return stale != null ? JObject.Parse(stale) : null;
            }
            JObject value;
            if (budget != null) value = await budget.Read("api|" + sk + p, Load, Cached);
            else { try { value = await Load(); } catch { value = Cached(); } }
            // Результат общей работы не принадлежит одному экрану: subscribed и прочие поля меняем только в копии.
            return value == null ? null : (JObject)value.DeepClone();
        }

        if (mode == "watching")
        {
            var s = await Get("watching/serials?subscribed=1");
            var all = new JArray();
            foreach (var i in (JArray)(s?["items"] ?? new JArray())) { i["subscribed"] = true; all.Add(i); }
            return (all, 1, 1);
        }

        string path = mode switch
        {
            "fresh_movie" => $"items/fresh?type=movie&perpage=20&page={page}",
            "fresh_serial" => $"items/fresh?type=serial&perpage=20&page={page}",
            _ when mode.StartsWith("bookmark:") => $"bookmarks/{mode.Substring(9)}?perpage=20&page={page}",
            _ => null
        };
        if (path == null) return (new JArray(), 1, 1);

        var d = await Get(path);
        var pg = d?["pagination"];
        return ((JArray)(d?["items"] ?? new JArray()), (int)(pg?["current"] ?? page), (int)(pg?["total"] ?? 1));
    }

    // Список kino.pub в виде штатных карточек Lampa (TMDB). Что сопоставить не удалось — отдаём как kp_legacy.
    // Строки главной просят одни и те же списки несколько раз подряд (по несколько одновременных запросов на строку): отвечаем
    // одной общей работой и коротко держим готовый ответ. Строки, зависящие от просмотра, живут 3 секунды, остальные 30.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime at, Lazy<Task<(string body, int code)>> run)> cardsCache = new();
    static readonly object cardsLock = new();
    // Готовая лента главного экрана: несколько страниц уже склеены, чтобы ряд не обрывался на первой короткой порции.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime at, JArray cards, bool more)> stripCache = new();
    static long lastStripInvalidationMs;
    public static void InvalidateStripsDebounced()
    {
        long now = Environment.TickCount64;
        long prev = Interlocked.Read(ref lastStripInvalidationMs);
        if (now - prev < 2000 || Interlocked.CompareExchange(ref lastStripInvalidationMs, now, prev) != prev) return;
        stripCache.Clear();
        foreach (var k in cardsCache.Keys.ToList())
        {
            if (k.Contains("|continue|") || k.Contains("|watching|") || k.Contains("|watching_anime|") || k.Contains("|my_movies|") || k.Contains("|my_cartoons|") || k.Contains("|my_anime_movies|") || k.Contains("|watching_cartoons|") || k.Contains("|history|"))
                continue;
            cardsCache.TryRemove(k, out _);
        }
        ProfileCatalogPages.InvalidatePools();
        KpUnified.InvalidateTopPools();
    }

    static JObject[] CachedCards(List<JObject> items)
        => items.Select(kp =>
        {
            long id = (long?)kp["id"] ?? 0;
            var card = KpMap.CardForKp(id);
            if (card == null) return null;
            card["kp_id"] = id;
            card["kp_type"] = kp["type"];
            if (kp["new"] != null) card["kp_new"] = kp["new"].DeepClone();
            if (kp["subscribed"] != null) card["kp_subscribed"] = kp["subscribed"].DeepClone();
            return card;
        }).ToArray();

    [HttpGet, AllowAnonymous]
    [Route("kp/cards")]
    public async Task<ActionResult> Cards(string mode, int page = 1, string sbx = null)
    {
        if (!string.IsNullOrEmpty(sbx) && !Guard.Ok(Request)) return new ContentResult { Content = "{\"error\":\"forbidden\"}", ContentType = "application/json", StatusCode = 403 };
        IDisposable sb;
        try { sb = HomeDb.Enter(sbx); } catch { return new ContentResult { Content = "{\"error\":\"no sandbox\"}", ContentType = "application/json", StatusCode = 404 }; }
        using var _sb = sb;
        // Hiding/clearing history must be visible on the very next request.
        if(mode=="history")return await CardsCore(mode,page);
        if (mode != null && mode.StartsWith("collection:", StringComparison.Ordinal))
        {
            if (Profiles.Enabled && Profiles.Current?.Child == true)
                return Json(new { results = new JArray(), page = 1, total_pages = 1, has_more = false });
            var m = System.Text.RegularExpressions.Regex.Match(mode, @"^collection:(\d{1,9})$");
            if (!m.Success || !long.TryParse(m.Groups[1].Value, out long colId) || colId < 1)
                return new ContentResult { Content = "{\"error\":\"bad_collection\"}", ContentType = "application/json", StatusCode = 400 };
            var colData = await CubCollections.GetItemsAsync(colId, page);
            if (colData == null)
                return new ContentResult { Content = "{\"error\":\"collection_unavailable\"}", ContentType = "application/json", StatusCode = 502 };
            if (Profiles.Enabled) colData = await ProfilePolicy.Filter(colData) as JObject ?? colData;
            var colResults = colData["results"] as JArray ?? new JArray();
            await Availability.Filter(colResults, "movie", null, Prof(), 2200, strict: false);
            await CardQuality.Enrich(colResults);
            ReleasePolicy.DropBlocked(colResults);
            int totalPages = Math.Clamp((int?)colData["total_pages"] ?? 1, 1, 20);
            int curPage = Math.Clamp(page, 1, 20);
            return Json(new { results = colResults, page = curPage, total_pages = totalPages, has_more = curPage < totalPages, retry_page = false });
        }
        if (int.TryParse(Request.Query["strip"].FirstOrDefault(), out int stripN) && stripN > 0)
            return await HomeStrip(mode, Math.Clamp(stripN, 12, 30));
        string key = $"{Profiles.CurrentId}|{Profiles.Current?.PolicyRev}|{sbx}|{mode}|{page}|{Prof()}|{Request.Query["dev"].FirstOrDefault()}|{Request.Query["months"].FirstOrDefault()}";
        if(ProfileCatalogPages.Supports(mode))
        {
            if(page<1||page>500)return new ContentResult{Content="{\"error\":\"bad_page\"}",ContentType="application/json",StatusCode=400};
            if(Profiles.Current?.Child!=true && CatalogRegistry.IsEnabled)
            {
                int months = 3; double minRate = 7.9;
                if(mode=="top_new")
                {
                    try
                    {
                        string dv = Request.Query["dev"].FirstOrDefault();
                        if(DeviceStore.ValidId(dv))
                        {
                            var dc = DeviceStore.Hello(dv, null, null) ?? new JObject();
                            if(int.TryParse((string)dc["mc_topnew"], out int mo) && mo>=0 && mo<=120) months = mo;
                            if(double.TryParse((string)dc["mc_toprate"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mr) && mr>=5 && mr<=9.5) minRate = mr;
                        }
                        if(int.TryParse(Request.Query["months"].FirstOrDefault(), out int mq) && mq>=0 && mq<=120) months = mq;
                    } catch { }
                }
                int devCap = DeviceStore.EffectiveMaxHeight(Profiles.Current?.Device);
                var dbPage = await CatalogRegistry.TryReadPageAsync(mode, page, months, minRate, devCap);
                if(dbPage.handled)
                {
                    await CardQuality.Enrich(dbPage.results);
                    ReleasePolicy.DropBlocked(dbPage.results);
                    return Json(new{results=dbPage.results,page,total_pages=dbPage.pages,has_more=dbPage.more,retry_page=false});
                }
            }
            string poolKey=$"{Profiles.CurrentId}|{Profiles.Current?.PolicyRev ?? 0}|{sbx}|{mode}|{Prof()}|{Request.Query["dev"]}|{Request.Query["months"]}|{Request.Query["catalog_session"]}";
            try
            {
                var filled=await ProfileCatalogPages.Get(poolKey,page,async sourcePage=>{
                    var raw=await CardsCore(mode,sourcePage,true) as ContentResult;
                    if(raw==null||(raw.StatusCode??200)!=200)throw new System.Net.Http.HttpRequestException("catalog_source_unavailable");
                    var data=JObject.Parse(raw.Content);
                    return(data["results"] as JArray??new JArray(),(int?)data["total_pages"]??1);
                },async candidates=>{
                    if(mode!="top_new")await Availability.Filter(candidates,(mode=="new_movie"||mode=="new_cartoon"||mode=="ru_movie")?"movie":"tv",null,Prof(),1500,strict:true);
                },HttpContext.RequestAborted);
                await CardQuality.Enrich(filled.results);
                ReleasePolicy.DropBlocked(filled.results);
                return Json(new{results=filled.results,page,total_pages=filled.pages,has_more=filled.more,retry_page=filled.more&&filled.results.Count==0});
            }catch{return new ContentResult{Content="{\"error\":\"catalog_unavailable\"}",ContentType="application/json",StatusCode=502};}
        }
        bool live = mode == "continue" || mode == "watching" || mode == "watching_anime" || mode == "my_movies" || mode == "my_cartoons" || mode == "watching_cartoons" || mode == "history";
        var ttl = TimeSpan.FromSeconds(live ? 3 : 30);
        bool fresh = Request.Query["fresh"].FirstOrDefault() == "1";
        Lazy<Task<(string body, int code)>> lazy;
        // проверка и создание общей работы — под одним замком: одновременные первые запросы не запускают одинаковую работу по нескольку раз
        lock (cardsLock)
        {
            if (!fresh && cardsCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.at < ttl) lazy = hit.run;
            else
            {
                lazy = new Lazy<Task<(string body, int code)>>(async () =>
                {
                    var res = await CardsCore(mode, page);
                    if (res is ContentResult cr) return (cr.Content, cr.StatusCode ?? 200);
                    return ("{\"error\":\"failed\"}", 500);
                });
                cardsCache[key] = (DateTime.UtcNow, lazy);
            }
        }
        var r = await lazy.Value;
        if (r.code != 200) cardsCache.TryRemove(key, out _);   // ошибки не запоминаем
        if (cardsCache.Count > 200) foreach (var k in cardsCache.Where(kv => DateTime.UtcNow - kv.Value.at > TimeSpan.FromMinutes(5)).Select(kv => kv.Key).ToList()) cardsCache.TryRemove(k, out _);
        return new ContentResult { Content = r.body, ContentType = "application/json; charset=utf-8", StatusCode = r.code };
    }

    async Task<(JArray results, bool more, bool timedOut)> FetchPage(string mode, int page, int filterBudgetMs = 1500)
    {
        if (Profiles.Current?.Child == true && ProfileCatalogPages.Supports(mode))
        {
            string poolKey = $"{HomeDb.SandboxId}|{Profiles.CurrentId}|{Profiles.Current.PolicyRev}|{mode}|{Prof()}|{Request.Query["dev"]}|{Request.Query["months"]}";
            bool childTimedOut = false;
            var filled = await ProfileCatalogPages.Get(poolKey, page, async sourcePage =>
            {
                var raw = await CardsCore(mode, sourcePage, true) as ContentResult;
                if (raw == null || (raw.StatusCode ?? 200) != 200) throw new System.Net.Http.HttpRequestException("catalog_source_unavailable");
                var data = JObject.Parse(raw.Content);
                return (data["results"] as JArray ?? new JArray(), (int?)data["total_pages"] ?? 1);
            }, async candidates =>
            {
                if (mode != "top_new")
                {
                    var fr = await Availability.Filter(candidates, (mode == "new_movie" || mode == "new_cartoon" || mode == "ru_movie") ? "movie" : "tv", null, Prof(), filterBudgetMs, strict: true);
                    if (fr.TimedOut > 0) childTimedOut = true;
                }
            }, fill: true);
            await CardQuality.Enrich(filled.results);
            ReleasePolicy.DropBlocked(filled.results);
            return (filled.results, filled.more, childTimedOut);
        }
        var res = await CardsCore(mode, page, filterBudgetMs: filterBudgetMs);
        if (res is not ContentResult cr || (cr.StatusCode ?? 200) != 200) throw new System.Net.Http.HttpRequestException("catalog_page_unavailable");
        var body = JObject.Parse(cr.Content ?? "{}");
        var results = body["results"] as JArray ?? new JArray();
        int total = (int?)body["total_pages"] ?? 1;
        bool pageMore = (bool?)body["has_more"] == true || page < total;
        bool timedOut = (bool?)body["filter_timed_out"] == true;
        return (results, pageMore, timedOut);
    }

    async Task<ActionResult> HomeStrip(string mode, int want)
    {
        bool personal = mode is "continue" or "watching" or "watching_anime" or "my_movies" or "my_cartoons" or "my_anime_movies" or "watching_cartoons";
        var ttl = personal ? TimeSpan.FromSeconds(90) : TimeSpan.FromMinutes(10);
        string key = $"strip|{HomeDb.SandboxId}|{Profiles.CurrentId}|{Profiles.Current?.PolicyRev}|{mode}|{Prof()}|{Request.Query["dev"].FirstOrDefault()}|{Request.Query["months"].FirstOrDefault()}|{want}";
        bool fresh = Request.Query["fresh"].FirstOrDefault() == "1";
        stripCache.TryGetValue(key, out var hit);
        if (!personal && !fresh && hit.cards != null && DateTime.UtcNow - hit.at < ttl)
        {
            var cloned = (JArray)hit.cards.DeepClone();
            EnrichAnimeHas(cloned);
            return Json(new { results = cloned, page = 1, total_pages = 1, has_more = hit.more });
        }
        var acc = new List<JObject>();
        var seen = new HashSet<string>();
        bool sourceMore = false;
        bool stoppedEarly = false;
        bool hadTimeout = false;
        bool childCatalog = Profiles.Current?.Child == true && ProfileCatalogPages.Supports(mode);
        var deadline = DateTime.UtcNow.AddSeconds(personal ? 4 : childCatalog ? 20 : 8);
        try
        {
            int emptyPages = 0;
            for (int p = 1; p <= 8 && acc.Count < want; p++)
            {
                if (DateTime.UtcNow >= deadline && acc.Count > 0) { stoppedEarly = sourceMore; break; }
                int remMs = (int)Math.Max(0, (deadline - DateTime.UtcNow).TotalMilliseconds);
                int budget = Math.Clamp(remMs / 2, 400, 1500);
                var (pageCards, pageMore, pageTimedOut) = await FetchPage(mode, p, budget);
                if (pageTimedOut) hadTimeout = true;
                int before = acc.Count;
                foreach (var c in pageCards.Children<JObject>())
                {
                    string id = ((string)c["media_type"] ?? (c["name"] != null ? "tv" : "movie")) + ":" + (c["id"] ?? c["kp_id"]);
                    if (seen.Add(id)) acc.Add((JObject)c.DeepClone());
                }
                sourceMore = pageMore;
                if (!pageMore) break;
                if (acc.Count == before)
                {
                    if (++emptyPages >= 3) { stoppedEarly = true; break; }
                }
                else emptyPages = 0;
            }
        }
        catch
        {
            if (!personal && !fresh && hit.cards != null) return Json(new { results = hit.cards, page = 1, total_pages = 1, has_more = hit.more });
            if (acc.Count == 0) return Json(new { error = "failed" }, 502);
        }
        bool more = acc.Count > want || sourceMore;
        var cards = new JArray(acc.Take(want));
        if (!personal && !stoppedEarly && !hadTimeout && cards.Count > 0) stripCache[key] = (DateTime.UtcNow, (JArray)cards.DeepClone(), more);
        EnrichAnimeHas(cards);
        if (stripCache.Count > 80)
            foreach (var stale in stripCache.Where(kv => DateTime.UtcNow - kv.Value.at > TimeSpan.FromMinutes(30)).Select(kv => kv.Key).ToList())
                stripCache.TryRemove(stale, out _);
        return Json(new { results = cards, page = 1, total_pages = 1, has_more = more });
    }

    async Task<ActionResult> CardsCore(string mode, int page, bool catalogScan = false, int filterBudgetMs = 1500)
    {
        // «Мои аниме» — тот же список «Я смотрю», но только аниме; «Мои сериалы» — всё остальное
        bool cartoonRow=mode=="watching_cartoons";
        bool animeMovies=mode=="my_anime_movies",cartoonMovies=mode=="my_cartoons";
        if(animeMovies||cartoonMovies)mode="my_movies";
        bool animeRow = mode == "watching_anime";
        if(cartoonRow)mode="watching";
        if (animeRow) mode = "watching";
        // Общие новинки (TMDB + kino.pub) и библиотека Plex
        if (mode == "top_new" || mode == "new_movie" || mode == "new_cartoon" || mode == "new_cartoon_series" || mode == "new_serial" || mode == "anime" || mode == "ru_serial" || mode == "ru_movie" || mode == "my_movies" || (mode ?? "").StartsWith("plex"))
        {
            try
            {
                // Новинки собираются из TMDB. Токен Кинопаба здесь не запрашиваем: мёртвый сервис не должен задерживать ленту.
                string tok0 = null;
                bool cloudUnavailable = false;
                (JArray results, int totalPages) r;
                async Task<(JArray results,int pages)> LoadPublicSource()
                {
                    (JArray results,int totalPages) source;
                    if (mode == "top_new")
                    {
                        // порог рейтинга и окно (месяцев) — из настроек устройства; по умолчанию 7.9 и 3 месяца
                        int months = 3; double minRate = 7.9;
                        try
                        {
                            string dv = Request.Query["dev"].FirstOrDefault();
                            if (DeviceStore.ValidId(dv))
                            {
                                var dc = DeviceStore.Hello(dv, null, null) ?? new JObject();
                                if ((string)dc["mc_top"] == "0") return (new JArray(),1);   // лента выключена на этом устройстве
                                if (int.TryParse((string)dc["mc_topnew"], out int mo) && mo >= 0 && mo <= 120) months = mo;
                                if (double.TryParse((string)dc["mc_toprate"], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double mr) && mr >= 5 && mr <= 9.5) minRate = mr;
                            }
                            if (int.TryParse(Request.Query["months"].FirstOrDefault(), out int mq) && mq >= 0 && mq <= 120) months = mq;
                        }
                        catch { }
                        source = await KpUnified.TopNew(page, KpUnified.BestNoveltyMonths, minRate, tok0, catalogScan,
                            Request.Query["fresh"].FirstOrDefault() == "1");
                    }
                    else if (mode == "new_movie") { KpFresh.Ensure(Prof()); source = await KpUnified.NewReleases("movie", page, tok0, requireSource:catalogScan); }
                    else if (mode == "new_cartoon") source = await KpUnified.CartoonList(page);
                    else if (mode == "new_cartoon_series") source = await KpUnified.CartoonSeriesList(page);
                    else if (mode == "new_serial") { KpFresh.Ensure(Prof()); source = await KpUnified.NewReleases("tv", page, tok0, "no", requireSource:catalogScan); }
                    else if (mode == "anime") source = await KpUnified.AnimeList(page);
                    else if (mode == "ru_serial") source = await KpUnified.RussianList("tv", page);
                    else if (mode == "ru_movie") source = await KpUnified.RussianList("movie", page);
                    else if (mode == "my_movies") source = (await WatchListController.MyMovies(), 1);
                    else source = await KpUnified.PlexList(mode.Contains(':') ? mode.Substring(mode.IndexOf(':') + 1) : null, page);
                    return (source.results,source.totalPages);
                }
                if (catalogScan && ProfileCatalogPages.Supports(mode))
                {
                    // No catalog_session/viewer in this raw key. Authorization,
                    // age filtering and personal progress are never cached here.
                    string sourceOptions = "";
                    if (mode == "top_new" && DeviceStore.ValidId(Request.Query["dev"].FirstOrDefault())) {
                        var dc = DeviceStore.Hello(Request.Query["dev"].FirstOrDefault(), null, null);
                        sourceOptions = (string)dc?["mc_top"]+":"+(string)dc?["mc_toprate"];
                    }
                    string sourceKey = string.Join("|", HomeDb.SandboxId, Prof(), KpStore.AcctGen(Prof()),
                        mode, page, sourceOptions, Request.Query["months"].ToString(),
                        tok0 == null ? "local" : "cloud", DateTime.UtcNow.ToString("yyyy-MM-dd"));
                    r = await ProfileCatalogPages.Source(sourceKey, LoadPublicSource);
                }
                else r = await LoadPublicSource();
                if(Profiles.Current?.Child==true)
                {
                    var cards = r.results.Children<JObject>().Where(card => !catalogScan || Availability.HasRu(card)).ToList();
                    var kept = new List<JObject>();
                    var wait = new List<JObject>();
                    foreach (var card in cards)
                    {
                        var decision = ProfilePolicy.Classify(card, enqueue: !catalogScan);
                        if (decision == ProfilePolicy.AgeDecision.Allow) kept.Add(card);
                        else if (catalogScan && decision == ProfilePolicy.AgeDecision.Pending) wait.Add(card);
                    }
                    // Возраст ещё не известен: в этой же загрузке ленты его узнаём, а не оставляем одну уже проверенную карточку.
                    if (wait.Count > 0)
                    {
                        using var ageBudget = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                        var work = wait.Select(async card =>
                        {
                            try
                            {
                                if (await ProfilePolicy.Allows(card).WaitAsync(ageBudget.Token))
                                    lock (kept) kept.Add(card);
                            }
                            catch { }
                        });
                        try { await Task.WhenAll(work); } catch { }
                    }
                    r.results = new JArray(kept);
                }
                // русское название и русская озвучка (kino.pub или живая раздача); библиотеку Plex не трогаем
                if(catalogScan)r.results=new JArray(r.results.Children<JObject>().Where(Availability.HasRu));
                bool filterTimedOut = false;
                if (!catalogScan && !(mode ?? "").StartsWith("plex") && mode != "my_movies" && mode != "top_new")
                {
                    var fr = await Availability.Filter(r.results, (mode == "new_movie" || mode == "new_cartoon" || mode == "ru_movie") ? "movie" : "tv", tok0, Prof(), filterBudgetMs, strict: true);
                    filterTimedOut = fr.TimedOut > 0;
                }
                if(mode=="my_movies")foreach(var card in r.results.Children<JObject>().ToList()){
                    string kind=CardKind.Kind(card);if(animeMovies?kind!="anime_movie":cartoonMovies?kind!="cartoon_movie":kind!="movie")card.Remove();
                }
                if (!catalogScan && page == 1 && (mode == "new_movie" || mode == "new_serial")
                    && ProfileLibrary.LiftOnlyAllowed() && HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabled("lift") && LiftRuntime.IsConfigured)
                {
                    string lfMedia = mode == "new_serial" ? "tv" : "movie";
                    int minYear = DateTime.UtcNow.Year - 1;
                    var matchedIds = LiftBindings.GetMatchedItemIds();
                    var tmdbTitles = r.results.Children<JObject>().Select(c =>
                    {
                        string ru = (string)(lfMedia == "tv" ? c["name"] : c["title"]) ?? "";
                        string orig = (string)(lfMedia == "tv" ? c["original_name"] : c["original_title"]) ?? "";
                        string d = (string)(lfMedia == "tv" ? c["first_air_date"] : c["release_date"]) ?? "";
                        int yr = d.Length >= 4 && int.TryParse(d.Substring(0, 4), out int py) ? py : 0;
                        return (ru, orig, yr);
                    }).ToList();
                    int added = 0;
                    foreach (var lc in LiftOnlyStore.List(lfMedia))
                    {
                        if (added >= 5) break;
                        long lid = (long?)lc["lift_id"] ?? 0;
                        if (lid <= 0 || matchedIds.Contains(lid)) continue;
                        string ld = (string)(lfMedia == "tv" ? lc["first_air_date"] : lc["release_date"]) ?? "";
                        int lyr = ld.Length >= 4 && int.TryParse(ld.Substring(0, 4), out int py) ? py : 0;
                        if (lyr < minYear) continue;
                        string lName = (string)(lfMedia == "tv" ? lc["name"] : lc["title"]) ?? "";
                        string lOrig = (string)(lfMedia == "tv" ? lc["original_name"] : lc["original_title"]) ?? "";
                        var candMock = new JObject { ["name"] = lName, ["origin_name"] = lOrig, ["year"] = lyr, ["type"] = lfMedia == "tv" ? 3 : 1 };
                        bool dup = tmdbTitles.Any(t =>
                        {
                            var ts = new List<string>();
                            if (!string.IsNullOrWhiteSpace(t.ru)) ts.Add(t.ru);
                            if (!string.IsNullOrWhiteSpace(t.orig)) ts.Add(t.orig);
                            return ts.Count > 0 && LiftMatcher.ScoreCandidate(ts, t.yr, lfMedia, candMock) >= 60;
                        });
                        if (dup) continue;
                        r.results.Add(lc);
                        added++;
                    }
                }
                if(!catalogScan)await CardQuality.Enrich(r.results);
                if(!catalogScan && mode != "my_movies" && !(mode ?? "").StartsWith("plex"))
                    ReleasePolicy.DropBlocked(r.results);
                if(!catalogScan) EnrichAnimeHas(r.results);
                bool more=page<r.totalPages;
                return Json(new { results = r.results, page, total_pages = r.totalPages, has_more = more, kino_unavailable = cloudUnavailable, filter_timed_out = filterTimedOut });
            }
            catch (Exception ex) { return Json(new { error = "failed", message = ex.GetType().Name }, 502); }
        }

        // Единые списки по общей базе позиций (kino.pub + Lampa)
        if (mode == "continue" || mode == "history")
        {
            try
            {
                var (results, totalPages) = mode=="history" ? await HistoryStore.List(page,20) : await KpUnified.List(mode, page, 20, "movie");
                // «Продолжить просмотр» — только фильмы: начатые сериалы живут в «Я смотрю»
                if (mode == "continue")
                    foreach (var c in results.Children<JObject>().Where(c => c["name"] != null || c["original_name"] != null || c["number_of_seasons"] != null || c["first_air_date"] != null).ToList())
                        c.Remove();
                await CardQuality.Enrich(results);
                EnrichAnimeHas(results);
                return Json(new { results, page, total_pages = totalPages });
            }
            catch (Exception ex) { return Json(new { error = "failed", message = ex.GetType().Name }, 502); }
        }

        string prof = Prof();
        string tok = null;
        var budget = mode == "watching" ? new KinoListBudget(TimeSpan.FromSeconds(3), HttpContext.RequestAborted) : null;
        string scope = Profiles.CurrentId+"|"+prof + "|" + (KpStore.AcctGen(prof) ?? "-");
        // «Я смотрю» при профилях собирается из локальных отметок. Обновление Кинопаба идёт отдельным фоном (/kp/launch).
        if (!(Profiles.Enabled && mode == "watching"))
        {
            if (budget != null)
            {
                tok = await budget.Read("token|" + scope, () => KpStore.Token(prof), () => (string)null);
                if (tok == null) budget.MarkUnavailable();
            }
            else
            {
                var tokenBudget = new KinoListBudget(TimeSpan.FromSeconds(3), HttpContext.RequestAborted);
                tok = await tokenBudget.Read("token|" + scope, () => KpStore.Token(prof), () => (string)null);
            }
        }
        // «Я смотрю»: нет токена или обновление не удалось — это «часть Кинопаба недоступна», а не отказ всего списка; локальные подписки, отслеживание и просмотры собираются дальше
        if (tok == null && mode != "watching") return Json(new { error = "not_authorized" }, 401);

        try
        {
            var (items, cur, total) = (tok == null || (Profiles.Enabled && mode == "watching")) ? (new JArray(), 1, 1) : await Fetch(tok, mode ?? "", page, budget);
            var objs = items.Children<JObject>().ToList();
            JObject[] cards;
            if (tok == null) cards = new JObject[0];
            else if (budget == null) cards = await KpMap.ToTmdbCards(objs, tok);
            else
            {
                string input = items.ToString(Formatting.None);
                string mapKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input)));
                cards = await budget.Read("cards|" + scope + "|" + mapKey, () => KpMap.ToTmdbCards(objs, tok), () => CachedCards(objs));
                cards = cards.Select(card => card == null ? null : (JObject)card.DeepClone()).ToArray();
            }

            var results = new JArray();
            for (int i = 0; i < objs.Count; i++)
            {
                if (cards[i] != null) results.Add(cards[i]);
                else results.Add(new JObject { ["kp_legacy"] = true, ["kp"] = objs[i] });
            }

            // «Я смотрю»: к подпискам kino.pub добавляем тайтлы, отмеченные вручную (в том числе без Кинопаба)
            if (mode == "watching")
            {
                // убранные вручную («Убрать из Я смотрю») скрываем и среди карточек самого кино.пуб,
                // иначе фильм из его списка «смотрю» возвращался бы после каждого обновления
                var hid0 = KpUnified.Hidden();
                for (int i = results.Count - 1; i >= 0; i--)
                {
                    if (results[i] is not JObject r0 || r0["id"] == null) continue;
                    long tm0 = long.TryParse(r0["id"]?.ToString(), out long ptm0) ? ptm0 : 0;
                    if (tm0 <= 0) continue;
                    string md0 = (r0["name"] != null || r0["original_name"] != null || r0["number_of_seasons"] != null) ? "tv" : "movie";
                    if (hid0["w_" + tm0 + "_" + md0] != null) results.RemoveAt(i);
                }

                var have = new System.Collections.Generic.HashSet<long>(results.Children<JObject>().Select(r => long.TryParse(r["id"]?.ToString(), out long pid) ? pid : 0).Where(pid => pid > 0));
                foreach (var w in LocalWatchlist.Load().Children<JObject>().Where(x => (string)x["media"] == "tv"))
                {
                    string media = (string)w["media"]; long tmdb = (long)w["tmdb"];
                    if (have.Contains(tmdb)) continue;
                    var c = await KpMap.TmdbCard(media, tmdb);
                    if (c == null) continue;
                    long kpid = KpMap.CachedKp(media, tmdb);
                    if (kpid > 0) c["kp_id"] = kpid;
                    c["watch_manual"] = true;
                    results.Add(c);
                    have.Add(tmdb);
                }

                // и то, что начали смотреть в Lampa/Plex (по общим отметкам просмотра), если не убрано вручную
                var hid = KpUnified.Hidden();
                var (started, _) = await KpUnified.List("continue", 1, 300, "tv");
                foreach (var c in started.Children<JObject>())
                {
                    long tm = long.TryParse(c["id"]?.ToString(), out long ptm) ? ptm : 0;
                    if (tm <= 0) continue;
                    // сериал, который смотрели в Lampa, остаётся «отслеживаемым» насовсем: новый сезон через несколько месяцев вернёт его в ленту
                    if ((long?)c["watch_at"] is long wa0 && wa0 > 0) KpUnified.TrackAdd(tm, wa0);
                    if (have.Contains(tm)) continue;
                    string md = (c["name"] != null || c["original_name"] != null) ? "tv" : "movie";
                    if (md != "tv") continue;   // «Мои сериалы» — только сериалы; начатые фильмы живут в «Продолжить просмотр»
                    long wat = (long?)c["watch_at"] ?? 0;
                    var hk = hid["w_" + tm + "_" + md];
                    if (hk != null && wat <= (long)hk) continue;
                    c["watch_auto"] = true;
                    results.Add(c);
                    have.Add(tm);
                }

                // отслеживаемые раньше, но давно не смотренные (вне 45-дневного окна «Продолжить»): показываем, если не убраны вручную; дальше их скроет/вернёт проверка серий
                foreach (var (ttm, tat) in KpUnified.TrackList())
                {
                    if (have.Contains(ttm)) continue;
                    var hk2 = hid["w_" + ttm + "_tv"];
                    if (hk2 != null && tat <= (long)hk2) continue;
                    var c = await KpMap.TmdbCard("tv", ttm);
                    if (c == null) continue;
                    long kpid = KpMap.CachedKp("tv", ttm);
                    if (kpid > 0) c["kp_id"] = kpid;
                    c["watch_auto"] = true;
                    results.Add(c);
                    have.Add(ttm);
                }
            }

            if (mode == "watching")
            {
                for (int i = results.Count - 1; i >= 0; i--)
                    if (results[i] is JObject rc && rc["kp_legacy"] == null){var kind=CardKind.Kind(rc);if(animeRow?!kind.StartsWith("anime_"):cartoonRow?kind!="cartoon_series":kind!="series")results.RemoveAt(i);}
                if(animeRow)foreach(var movie in (await WatchListController.MyMovies()).Children<JObject>().Where(c=>CardKind.Kind(c)=="anime_movie"))results.Add(movie);
                if (!Profiles.Enabled) await KpBridge.AdjustNew(tok, results);
                else
                {
                    // Только уже скачанный снимок. Свежий запрос к Кинопабу ставит /kp/launch и экран его не ждёт.
                    await ProfileAvailability.EnrichCached(results, prof+"|"+KpStore.AcctGen(prof));
                }

                // Сериал, у которого всё вышедшее уже досмотрено, из «Мои сериалы/аниме» убираем — он вернётся сам, когда выйдет новая серия.
                // Смотрим по множеству серий (а не по максимальному номеру): пропущенная серия оставляет сериал в ленте.
                // Не трогаем то, что пользователь добавил вручную, и то, для чего не удалось узнать вышедшие серии.
                try
                {
                    var wsets = await KpUnified.WatchedSets();
                    var resets = await KpUnified.RecentResets();
                    var starts = await KpUnified.StartedFirst();
                    var tvTmdbs = results.Children<JObject>()
                        .Where(rc => rc["kp_legacy"] == null && CardKind.Media(rc) == "tv")
                        .Select(rc => long.TryParse(rc["id"]?.ToString(), out long pid) ? pid : 0)
                        .Where(id => id > 0)
                        .ToList();
                    var ruBatch = ReleasePolicy.EpisodesRuBatch("tv", tvTmdbs);
                    for (int i = results.Count - 1; i >= 0; i--)
                    {
                        if (results[i] is not JObject rc || rc["kp_legacy"] != null || (!Profiles.Enabled && (bool?)rc["watch_manual"] == true)) continue;
                        if (CardKind.Media(rc) != "tv") continue;
                        long tid = long.TryParse(rc["id"]?.ToString(), out long ptid) ? ptid : 0;
                        if (tid <= 0) continue;
                        bool fromKino = rc["kp_subscribed"] != null;
                        var seen = new HashSet<(int, int)>();
                        if (wsets.TryGetValue(tid, out var ws)) seen.UnionWith(ws);
                        long kpId = KpMap.CachedKp("tv", tid);
                        HashSet<(int, int)> ks = null;
                        if (kpId > 0 && tok != null)
                        {
                            ks = await budget.Read("seen|" + scope + "|" + tok.GetHashCode() + "|" + kpId,
                                () => KpUnified.KinoWatchedSet(kpId, tok), () => KpUnified.CachedKinoWatchedSet(kpId, tok));
                            if (ks == null) budget.MarkUnavailable();
                        }
                        if (ks != null) seen.UnionWith(ks);
                        // явный сброс — отдельное отрицательное состояние серии; не выводится из пересечения с положительным набором
                        resets.TryGetValue(tid, out var rs);
                        bool hadReset = rs != null && rs.Count > 0;
                        if (hadReset) seen.ExceptWith(rs);                                                                   // сильнее положительной отметки Кинопаба, пока мост не снял её
                        var aired = KpUnified.AiredFromCard(rc) ?? await KpUnified.AiredCounts(tid);
                        int? startFirst = starts.TryGetValue(tid, out int fs) ? fs : (int?)null;
                        var unseenList = KpUnified.UnseenAiredList(aired, seen, startFirst, rs);
                        int? unseen = unseenList?.Count;
                        if (unseen.HasValue && (Profiles.Enabled || tok == null) && rc["kp_new"] == null)
                            rc["kp_new"] = unseen.Value;
                        if (unseenList != null && unseenList.Count > 0)
                        {
                            int nKp = 0;
                            bool kpChecked = kpId <= 0;
                            if (kpId > 0)
                            {
                                kpChecked = KpItemStore.Get(kpId) != null;
                                var kpEps = KpItemStore.EpisodeSet(kpId);
                                if (kpEps.Count > 0) nKp = unseenList.Count(x => kpEps.Contains(x));
                            }
                            rc["kp_new_kp"] = nKp;

                            ruBatch.TryGetValue(tid, out var ruMap);
                            int nTor = 0;
                            bool anyUnindexed = false;
                            foreach (var ep in unseenList)
                            {
                                if (ruMap != null && ruMap.TryGetValue(ep, out bool hasRu))
                                {
                                    if (hasRu) nTor++;
                                }
                                else anyUnindexed = true;
                            }
                            rc["kp_new_tor"] = nTor;
                            if (anyUnindexed)
                            {
                                string origTitle = (string)rc["original_name"] ?? (string)rc["name"];
                                ReleaseIndexer.TryEnsureCooldown("tv", tid, origTitle);
                            }

                            int? nAn = null;
                            if (animeRow)
                            {
                                var anEps = AltsController.AnimeEpisodesCached(tid);
                                if (anEps != null)
                                {
                                    nAn = unseenList.Count(x => anEps.Contains(x));
                                    rc["kp_new_an"] = nAn.Value;
                                }
                            }
                        }

                        int? nLf = null;
                        if (ProfilePolicy.SourceEnabled("lift") && LiftRuntime.IsConfigured)
                        {
                            var lb = LiftBindings.GetTitle("tv", tid);
                            if (lb == null) LiftMatcher.TryScheduleMatch(LiftRuntime.Client, "tv", tid);
                            long lfItem = (string)lb?["status"] == "matched" ? ((long?)lb?["item"] ?? 0) : 0;
                            if (lfItem > 0)
                            {
                                rc["lf_has"] = true;
                                var lfEps = LiftPlaylistCache.EpisodeSet(lfItem);
                                bool behind = aired != null && aired.Any(kv => kv.Key > 0 && Enumerable.Range(1, kv.Value).Any(e => !lfEps.Contains((kv.Key, e))));
                                if (LiftPlaylistCache.Get(lfItem, allowStale: false) == null || behind)
                                    LiftPlaylistCache.TryScheduleRefresh(LiftRuntime.Client, lfItem);

                                if (lfEps.Count > 0)
                                {
                                    var lfPositive = lfEps.Where(x => x.s > 0).ToList();
                                    bool compatible = true;
                                    if (aired != null && aired.Count > 0 && lfPositive.Count > 0)
                                    {
                                        var airedSet = new HashSet<(int s, int e)>();
                                        foreach (var kv in aired)
                                        {
                                            if (kv.Key <= 0) continue;
                                            for (int ep = 1; ep <= kv.Value; ep++) airedSet.Add((kv.Key, ep));
                                        }
                                        if (airedSet.Count > 0)
                                        {
                                            int inter = lfPositive.Count(x => airedSet.Contains(x));
                                            int minCount = Math.Min(lfPositive.Count, airedSet.Count);
                                            if (inter * 2 < minCount) compatible = false;
                                        }
                                    }
                                    if (compatible)
                                    {
                                        nLf = lfPositive.Count(x =>
                                            (!startFirst.HasValue || x.s >= startFirst.Value || (rs != null && rs.Contains(x)))
                                            && !seen.Contains(x));
                                        rc["kp_new_lf"] = nLf.Value;
                                    }
                                }
                            }
                        }

                        int? nTt = null;
                        if (TeamPlayRuntime.IsEnabled && ProfilePolicy.SourceEnabled("teamplay"))
                        {
                            var tpe = TeamPlayStore.Get("tv", tid);
                            if (tpe != null && tpe.Entitled)
                            {
                                rc["tt_has"] = true;
                                var tpEps = TeamPlayStore.EpisodeSet(tpe);
                                if (tpEps.Count == 0 && TeamPlayStore.LoadAuth() != null)
                                    _ = System.Threading.Tasks.Task.Run(() => TeamPlayScanner.EnsureResolvedAsync("tv", tid));
                                bool tpBehind = aired != null && aired.Any(kv => kv.Key > 0 && Enumerable.Range(1, kv.Value).Any(e => !tpEps.Contains((kv.Key, e))));
                                if (tpBehind && TeamPlayStore.LoadAuth() != null)
                                    _ = System.Threading.Tasks.Task.Run(() => TeamPlayScanner.EnsureResolvedAsync("tv", tid));
                                if (tpEps.Count > 0)
                                {
                                    var tpPos = tpEps.Where(x => x.s > 0).ToList();
                                    nTt = tpPos.Count(x =>
                                        (!startFirst.HasValue || x.s >= startFirst.Value || (rs != null && rs.Contains(x)))
                                        && !seen.Contains(x));
                                    rc["kp_new_tt"] = nTt.Value;
                                }
                            }
                        }

                        if ((nLf ?? 0) > 0) continue;
                        if ((nTt ?? 0) > 0) continue;
                        if (Profiles.Enabled && (int?)rc["kp_new"] > 0) continue;
                        if (fromKino && (int?)rc["kp_new"] != 0) continue;                 // у подписки Кинопаба есть непросмотренные серии
                        if (seen.Count == 0) { if (fromKino && !hadReset && ks != null) results.RemoveAt(i); continue; }      // состояние Кинопаба не прочитано (ks==null) — это «неизвестно», а не основание скрыть карточку
                        if (unseen == 0) results.RemoveAt(i);
                    }
                    if (!animeRow && !cartoonRow && ProfileLibrary.LiftOnlyAllowed() && HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabled("lift") && LiftRuntime.IsConfigured)
                    {
                        var myLifts = ProfileLibrary.MyLift("tv");
                        if (myLifts.Count > 0)
                        {
                            var lfSeenMap = new Dictionary<long, HashSet<(int, int)>>();
                            HomeDb.With(c =>
                            {
                                foreach (var r in HomeDb.Query(c, "SELECT id, op, p FROM timeline WHERE profile_id=@profile AND id LIKE 'tv-lf%-s%'", new (string, object)[0]))
                                {
                                    string sid = (string)r[0] ?? "";
                                    string op = r[1] as string ?? "";
                                    if (op == "reset") continue;
                                    double p = r[2] == DBNull.Value ? 0 : Convert.ToDouble(r[2]);
                                    if (op != "completed" && p < 85) continue;
                                    var m = System.Text.RegularExpressions.Regex.Match(sid, @"^tv-lf(\d+)-s(\d+)e(\d+)$");
                                    if (m.Success && long.TryParse(m.Groups[1].Value, out long lid) && int.TryParse(m.Groups[2].Value, out int sn) && int.TryParse(m.Groups[3].Value, out int en) && sn > 0 && en > 0)
                                    {
                                        if (!lfSeenMap.TryGetValue(lid, out var set)) lfSeenMap[lid] = set = new HashSet<(int, int)>();
                                        set.Add((sn, en));
                                    }
                                }
                                return 0;
                            });
                            var lfHid = KpUnified.Hidden();
                            var lfHave = new HashSet<long>(tvTmdbs);
                            foreach (var (_, lid, _, lfCard) in myLifts)
                            {
                                if (lfHid["w_lf" + lid + "_tv"] != null) continue;
                                if (LiftBindings.TryGetTmdbForItem(lid, out string bm, out long bTmdb) && bm == "tv" && lfHave.Contains(bTmdb)) continue;
                                lfSeenMap.TryGetValue(lid, out var lseen);
                                lseen ??= new HashSet<(int, int)>();
                                var lfEps = LiftPlaylistCache.EpisodeSet(lid);
                                if (lfEps.Count == 0)
                                {
                                    LiftPlaylistCache.TryScheduleRefresh(LiftRuntime.Client, lid);
                                    var clone = (JObject)lfCard.DeepClone();
                                    clone["watch_manual"] = true;
                                    results.Add(clone);
                                    continue;
                                }
                                int lfUnseen = lfEps.Count(x => x.s > 0 && !lseen.Contains(x));
                                if (lfUnseen == 0 && lseen.Count > 0) continue;
                                var clone2 = (JObject)lfCard.DeepClone();
                                clone2["watch_manual"] = true;
                                clone2["kp_new_lf"] = lfUnseen;
                                results.Add(clone2);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
                catch { }
            }
            if(mode=="watching")results=KpUnified.Chronological(results);
            await CardQuality.Enrich(results);
            EnrichAnimeHas(results);
            return budget?.Unavailable == true ? Json(new { results, page = cur, total_pages = total, kino_unavailable = true }) : Json(new { results, page = cur, total_pages = total });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return Json(new { error = "failed", message = ex.GetType().Name }, 502);
        }
    }

    static void EnrichAnimeHas(JArray cards)
    {
        if (cards == null || cards.Count == 0) return;
        var keys = new List<string>();
        var items = new List<(JObject rc, string key)>();
        foreach (var rc in cards.Children<JObject>())
        {
            if (!CardKind.IsAnime(rc)) continue;
            if (!long.TryParse(rc["id"]?.ToString(), out long id) || id <= 0) continue;
            string k = (CardKind.Media(rc) == "tv" ? "tv:" : "movie:") + id;
            keys.Add(k);
            items.Add((rc, k));
        }
        if (keys.Count == 0) return;
        var map = AnimeCatalog.HasBatch(keys, maxBgWarm: 4);
        foreach (var (rc, k) in items)
            if (map.TryGetValue(k, out bool has)) rc["an_has"] = has;
    }

    // Фильтр качества и русских дорожек для штатных строк CUB («Огонь», «Сейчас смотрят»).
    [HttpPost, AllowAnonymous]
    [Route("home/cub/filter")]
    public async Task<ActionResult> CubFilter()
    {
        Response.Headers["Cache-Control"] = "no-store";
        const int maxBytes = 262144;
        if (Request.ContentLength > maxBytes)
            return new ContentResult { Content = "{\"error\":\"body_too_large\"}", ContentType = "application/json; charset=utf-8", StatusCode = 413 };
        string raw;
        using (var ms = new System.IO.MemoryStream())
        {
            var buf = new byte[8192];
            int read;
            while ((read = await Request.Body.ReadAsync(buf, 0, buf.Length, HttpContext.RequestAborted)) > 0)
            {
                if (ms.Length + read > maxBytes)
                    return new ContentResult { Content = "{\"error\":\"body_too_large\"}", ContentType = "application/json; charset=utf-8", StatusCode = 413 };
                ms.Write(buf, 0, read);
            }
            raw = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        }
        JObject body;
        try { body = JObject.Parse(raw); }
        catch { return new ContentResult { Content = "{\"error\":\"invalid_json\"}", ContentType = "application/json; charset=utf-8", StatusCode = 400 }; }
        if (body["results"] is not JArray rawResults)
            return new ContentResult { Content = "{\"error\":\"bad_results\"}", ContentType = "application/json; charset=utf-8", StatusCode = 400 };

        string media = (string)body["media"] == "tv" ? "tv" : "movie";
        var results = new JArray();
        foreach (var item in rawResults.Children<JObject>().Take(40))
        {
            var copy = (JObject)item.DeepClone();
            if ((string)copy["media_type"] is not ("movie" or "tv"))
                copy["media_type"] = (copy["name"] != null || copy["first_air_date"] != null || copy["number_of_seasons"] != null) ? "tv" : media;
            results.Add(copy);
        }

        if (Profiles.Enabled)
        {
            var filtered = await ProfilePolicy.Filter(new JObject { ["results"] = results }) as JObject;
            results = filtered?["results"] as JArray ?? results;
        }
        await Availability.Filter(results, media, null, Prof(), 2800, strict: true, noCam: true);
        await CardQuality.Enrich(results, budgetMs: 1800);
        ReleasePolicy.DropBlocked(results, new[] { "TS" });
        return Json(new { results });
    }

    // Есть ли тайтлы в Кинопаб: keys=movie:603,tv:1396 -> { "movie:603": 113, "tv:1396": 0 }
    [HttpGet, AllowAnonymous]
    [Route("kp/has")]
    public ActionResult Has(string keys)
    {
        if (KpBrowser.CaptureEnabled && !KpBrowser.HasAnyUsableSlot())
            return Json(new JObject());
        var res = new JObject();
        foreach (var k in (keys ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Take(60))
        {
            var p = k.Split(':');
            if (p.Length != 2 || (p[0] != "movie" && p[0] != "tv") || !long.TryParse(p[1], out long id)) { res[k] = 0; continue; }
            res[k] = KpMap.CachedKp(p[0], id);
        }
        return Json(res);
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/progress")]
    public async Task<ActionResult> ProgressInfo(string type, long tmdb)
    {
        if (type != "movie" && type != "tv") return Json(new { error = "bad_type" }, 400);
        var p = await KpUnified.Progress(type, tmdb);
        return Json(new { progress = p });
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/lookup")]
    public async Task<ActionResult> Lookup(string type, long tmdb, bool discover = false, bool poll = false)
    {
        if ((type != "movie" && type != "tv") || tmdb <= 0) return Json(new { error = "bad_args" }, 400);
        if (KpBrowser.CaptureMappedCatalog)
        {
            if (!KpBrowser.HasAnyUsableSlot())
                return Json(new { kp = (long?)null, pending = false, inactive = true });
            var owner = HomeMedia.Profiles.Current;
            if (owner == null || owner.Child || !DeviceStore.ValidId(owner.Device))
                return Json(new { kp = (long?)null, pending = false });
            long item = KpMap.CachedKp(type, tmdb);
            if (item is >= 1 and <= 999999999)
            {
                bool checkingEps = false;
                if (type == "tv" && discover)
                {
                    checkingEps = KinoPubController.IsBackgroundCatalogInFlight(item);
                    var ct = HttpContext.RequestAborted;
                    try
                    {
                        var stored = KpItemStore.Get(item);
                        var cardObj = KpMap.CardForKp(item);
                        var aired = cardObj != null ? KpUnified.AiredFromCard(cardObj) : null;
                        if (aired == null)
                            aired = await KpUnified.AiredCounts(tmdb).WaitAsync(TimeSpan.FromSeconds(1.5), ct);
                        int targetSeason = KpItemStore.FirstBehindSeason(stored, aired);
                        if (targetSeason > 0)
                        {
                            if (aired != null && aired.TryGetValue(targetSeason, out int maxAired) && maxAired > 0)
                                _ = KpUnified.TmdbSeasonEpisodes(tmdb, targetSeason, maxAired, "ru");
                            bool isMy = ProfileLibrary.Has("tv", tmdb, "my");
                            string titleHint = isMy ? null : ((string)cardObj?["name"])?.Trim();
                            if (!isMy && string.IsNullOrEmpty(titleHint))
                            {
                                var tmdbCard = await KpMap.TmdbCard("tv", tmdb).WaitAsync(TimeSpan.FromSeconds(1.5), ct);
                                titleHint = ((string)tmdbCard?["name"])?.Trim();
                            }
                            if (isMy || !string.IsNullOrEmpty(titleHint))
                            {
                                KpPassiveSurf.NoteLiveActivity(KpBrowser.CaptureBinding(owner.Device)?.Slot);
                                if (KinoPubController.TryStartBackgroundCatalogRead(item, titleHint, targetSeason, cooldownSeconds: 3600, respectCooldown: true))
                                    checkingEps = true;
                            }
                        }
                    }
                    catch { }
                }
                return Json(new { kp = (long?)item, pending = false, episodes_checking = checkingEps });
            }
            if (KpMap.IsKnown(type, tmdb) || !discover || tmdb > int.MaxValue)
                return Json(new { kp = (long?)null, pending = false });
            KpPassiveSurf.NoteLiveActivity(KpBrowser.CaptureBinding(owner.Device)?.Slot);

            var cancellation = HttpContext.RequestAborted;
            try
            {
                var card = await KpMap.TmdbCard(type, tmdb).WaitAsync(TimeSpan.FromSeconds(4), cancellation);
                bool serial = type == "tv";
                string title = ((string)card?[serial ? "name" : "title"])?.Trim();
                string date = (string)card?[serial ? "first_air_date" : "release_date"];
                if (title is not { Length: > 0 and <= 160 } || date is not { Length: >= 4 }
                    || !int.TryParse(date.AsSpan(0, 4), out int year) || year is < 1870 or > 2100)
                    return Json(new { kp = (long?)null, pending = true });
                var (code, body) = await KpBrowser.SearchCaptureCatalog(tmdb, serial, title, year, poll, cancellation);
                if (code == 200)
                {
                    if (body["match"]?.Type == JTokenType.Integer)
                    {
                        item = KpMap.RememberCaptureMatch(tmdb, type, (long)body["match"], card);
                        if (item > 0 && KpItemStore.Get(item) == null)
                        {
                            try
                            {
                                var (cCode, cBody) = await KpBrowser.ReadCaptureCatalog(item, serial, title, 0, cancellation);
                                if (cCode == 200 && cBody["item"] is JObject capItem)
                                {
                                    KpItemStore.RememberCaptureItem(capItem);
                                    AltsController.InvalidateKp();
                                }
                            }
                            catch { }
                        }
                    }
                    else if ((string)body["status"] == "not_found")
                        KpMap.RememberCaptureMissing(tmdb, type);
                    return Json(new { kp = item > 0 ? (long?)item : null, pending = false,
                        ambiguous = (string)body["status"] == "ambiguous" });
                }
                if (code == 429 && body["retry_after"]?.Type == JTokenType.Integer)
                    Response.Headers["Retry-After"] = body["retry_after"].ToString();
                if (code != 202)
                    return Json(body, code);
                return Json(new { kp = (long?)null, pending = true,
                    checking = (bool?)body["checking"] == true });
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or TimeoutException or JsonException)
            {
                return Json(new { kp = (long?)null, pending = true });
            }
        }
        if (KpBrowser.CaptureCardMode)
        {
            var owner = HomeMedia.Profiles.Current;
            var card = KpBrowser.CaptureCard;
            long? configuredItem = owner != null && !owner.Child && DeviceStore.ValidId(owner.Device)
                && type == (KpBrowser.CaptureSeries ? "tv" : "movie") && card?.Tmdb == tmdb ? card?.KinoPub : null;
            return Json(new { kp = configuredItem, pending = false });
        }
        string prof = Prof();
        long? kp;
        try
        {
            kp = await KinoListWork<long?>.Start($"kp-badge:{HomeDb.SandboxId}:{prof}:{type}:{tmdb}",
                () => KpMap.LookupKpResult(type, tmdb, prof)).WaitAsync(TimeSpan.FromSeconds(8), HttpContext.RequestAborted);
        }
        catch (TimeoutException) { kp = null; }
        return Json(new { kp = kp > 0 ? kp : null, pending = !kp.HasValue });
    }
}
