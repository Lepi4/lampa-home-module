using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;

namespace HomeMedia;

public class SourceOperations : BaseController
{
    record Check(string state, string detail);
    static readonly SemaphoreSlim checkGate = new(1, 1);
    static readonly HttpClient local = new(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8) };
    static readonly HashSet<string> cacheExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".json", ".html", ".htm", ".jpg", ".jpeg", ".png", ".webp", ".avif", ".gif", ".svg", ".ico" };
    static object latest;
    static long checkedAt;
    static int clearingCache;

    ActionResult Reply(object data, int code = 200) =>
        new ContentResult { Content = JsonConvert.SerializeObject(data), ContentType = "application/json; charset=utf-8", StatusCode = code };

    [HttpGet, AllowAnonymous, Route("home/ops/sources")]
    public async Task<ActionResult> Sources()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Reply(new { error = "admin_required" }, 403);
        await checkGate.WaitAsync(HttpContext.RequestAborted);
        try
        {
            if (latest != null && HomeDb.Now() - Volatile.Read(ref checkedAt) < 120_000) return Reply(latest);
            var tmdb = RunCheck(Tmdb);
            var youtube = RunCheck(YouTube);
            var jacred = RunCheck(JacRed);
            var kinopub = RunCheck(KinoPub);
            var lift = RunCheck(Lift);
            var teamplay = RunCheck(TeamPlay);
            var cub = RunCheck(Cub);
            var collaps = RunCheck(Collaps);
            var syncHub = RunCheck(SyncHub);
            await Task.WhenAll(tmdb, youtube, jacred, kinopub, lift, teamplay, cub, collaps, syncHub);
            Volatile.Write(ref checkedAt, HomeDb.Now());
            latest = new { checked_at = Volatile.Read(ref checkedAt), tmdb = tmdb.Result, youtube = youtube.Result, jacred = jacred.Result, kinopub = kinopub.Result, lift = lift.Result, teamplay = teamplay.Result, cub = cub.Result, collaps = collaps.Result, sync_hub = syncHub.Result };
            return Reply(latest);
        }
        finally { checkGate.Release(); }
    }

    public static void InvalidateCache() => Volatile.Write(ref checkedAt, 0);

    static async Task<Check> RunCheck(Func<Task<Check>> check)
    {
        try { return await check(); }
        catch { return new("unavailable", "Проверка не прошла"); }
    }

    static async Task<Check> Tmdb()
    {
        // A constant local request checks the same proxy and cache used by the app.
        var card = await KpMap.Tmdb("tv/196322?language=ru", local);
        var poster = (string)card["poster_path"];
        if ((int?)card["id"] != 196322 || string.IsNullOrEmpty(poster) || !poster.StartsWith('/'))
            return new("unavailable", "Некорректная карточка");
        using var img = await local.GetAsync("http://127.0.0.1:9118/tmdb/img/t/p/w500" + poster);
        var bytes = await img.Content.ReadAsByteArrayAsync();
        if (!img.IsSuccessStatusCode || img.Content.Headers.ContentType?.MediaType != "image/jpeg"
            || bytes.Length < 3 || bytes[0] != 255 || bytes[1] != 216 || bytes[2] != 255)
            return new("unavailable", "Постер не загрузился");
        var monitor = TmdbMonitor();
        return monitor == false ? new("degraded", "Карточка и постер доступны. Монитор зафиксировал сбой TMDB")
            : new("ok", "Карточка и постер");
    }

    static bool? TmdbMonitor()
    {
        foreach (var name in new[] { "tmdb-health.json", "ops_dvb.json" })
        {
            try
            {
                var row = JObject.Parse(System.IO.File.ReadAllText(Path.Combine("database", name)));
                long age = HomeDb.Now() / 1000 - ((long?)row["checked_at"] ?? 0);
                if (age < 0 || age > 300) continue;
                if (name == "tmdb-health.json") return (bool?)row["ok"];
                if (row["tmdb"] is JObject state)
                    return (bool?)state["card"] == true && (bool?)state["image"] == true && (bool?)state["upstream_tls"] == true;
            }
            catch { }
        }
        return null;
    }

    static async Task<Check> YouTube()
    {
        string proxy = YtStore.Proxy;
        using var h = new SocketsHttpHandler { Proxy = NetworkProxy.Web(proxy), UseProxy = !string.IsNullOrEmpty(proxy),
            AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(4) };
        using var client = new HttpClient(h) { Timeout = TimeSpan.FromSeconds(8) };
        var extractor = YtStore.Run(8, "--version");
        using var response = await client.GetAsync("https://www.youtube.com/generate_204");
        if ((int)response.StatusCode != 204) return new("unavailable", "YouTube · HTTP " + (int)response.StatusCode);
        return string.IsNullOrWhiteSpace(await extractor) ? new("degraded", "YouTube отвечает, yt-dlp недоступен")
            : new("ok", "Доступ к YouTube и запуск yt-dlp");
    }

    static async Task<Check> JacRed()
    {
        var (valid, total) = await JacredSearch.Probe();
        if (total == 0) return new("unconfigured", "Нет включённых источников");
        return new(valid == 0 ? "unavailable" : valid < total ? "degraded" : "ok", "JSON поиска · " + valid + " из " + total);
    }

    static Task<Check> KinoPub()
    {
        bool assigned = false;
        foreach (var slot in KpBrowser.CaptureSlots())
        {
            var binding = KpChromeBindings.Read(slot);
            if (binding?.Device == null) continue;
            assigned = true;
            if (KpBrowser.CaptureState(binding) == "active")
                return Task.FromResult(new Check("ok", "Есть недавно подтверждённая сессия Chrome"));
        }
        return Task.FromResult(assigned
            ? new Check("degraded", "У назначенных браузеров нет свежего подтверждения входа")
            : new Check("unconfigured", "Браузер KinoPub не назначен"));
    }

    static Task<Check> Lift()
    {
        if (!LiftRuntime.IsConfigured) return Task.FromResult(new Check("unconfigured", "Ключ API не задан"));
        if (HomeDb.Get("module_lift") != "1") return Task.FromResult(new Check("unconfigured", "Выключен глобально"));
        int matched = 0;
        try { matched = LiftBindings.GetMatchedItemIds().Count; } catch { }
        try
        {
            string raw = HomeDb.Get("lift_novelty_status_v1");
            if (!string.IsNullOrEmpty(raw))
            {
                var n = JObject.Parse(raw);
                long backoff = (long?)n["backoff_until"] ?? 0;
                if (backoff > HomeDb.Now())
                    return Task.FromResult(new Check("degraded", "Защитная пауза обновления новинок · совпадений: " + matched));
                string err = (string)n["last_error"];
                if (!string.IsNullOrEmpty(err))
                    return Task.FromResult(new Check("degraded", "Ошибка новинок · совпадений: " + matched));
            }
        }
        catch { }
        return Task.FromResult(new Check("ok", "Включён · совпадений: " + matched));
    }

    static Task<Check> TeamPlay()
    {
        if (!TeamPlayRuntime.IsEnabled) return Task.FromResult(new Check("unconfigured", "Выключен глобально"));
        var auth = TeamPlayStore.LoadAuth();
        if (auth == null) return Task.FromResult(new Check("unconfigured", "Не привязан (нужен код)"));
        var sc = TeamPlayScanner.Status();
        long backoff = (long?)sc["backoff_until"] ?? 0;
        if (backoff > HomeDb.Now())
            return Task.FromResult(new Check("degraded", "Пауза сканирования · " + ((string)sc["last_error"] ?? "ошибка")));
        var st = TeamPlayStore.Stats();
        return Task.FromResult(new Check("ok", "Привязан · " + auth.UserLogin + " · слотов: " + TeamPlaySlots.Snapshot().Count + "/" + TeamPlayRuntime.MaxSlots));
    }

    static async Task<Check> Cub()
    {
        var list = await CubCollections.GetListAsync();
        if (list != null && list.Count > 0) return new("ok", "Подборки: " + list.Count + " шт.");
        return new("unavailable", "Не отвечает или Cloudflare 403");
    }

    static async Task<Check> Collaps()
    {
        if (HomeDb.Get("module_online") == "0") return new("unconfigured", "Выключен глобально");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        const string path = "http://127.0.0.1:9118/lite/collaps?imdb_id=tt0133093&kinopoisk_id=301&title=%D0%9C%D0%B0%D1%82%D1%80%D0%B8%D1%86%D0%B0&original_title=The+Matrix&rjson=true";
        using var resp = await local.GetAsync(path, cts.Token);
        if ((int)resp.StatusCode != 200) return new("unavailable", "HTTP " + (int)resp.StatusCode);
        string body = await resp.Content.ReadAsStringAsync(cts.Token);
        if (string.IsNullOrWhiteSpace(body) || body.TrimStart().StartsWith('<')) return new("unavailable", "Некорректный ответ");
        var j = JObject.Parse(body);
        if (j["data"] is JArray arr && arr.Count > 0) return new("ok", "Отвечает · вариантов: " + arr.Count);
        return new("unavailable", "Пустой ответ");
    }

    static async Task<Check> SyncHub()
    {
        var (state, detail) = await KpSyncService.ProbeHubAsync();
        return new(state, detail);
    }

    [HttpPost, AllowAnonymous, Route("home/ops/cache/reset")]
    public ActionResult ResetCache()
    {
        if (!Guard.AdminWrite(Request, HttpContext) || Request.Headers["X-Home-Cache-Reset"] != "1")
            return Reply(new { error = "admin_required" }, 403);
        if (Interlocked.Exchange(ref clearingCache, 1) != 0) return Reply(new { error = "cache_reset_in_progress" }, 409);
        try
        {
            var cache = new DirectoryInfo(Path.Combine(Directory.GetCurrentDirectory(), "cache"));
            var root = new DirectoryInfo(Path.Combine(cache.FullName, "static"));
            if (!root.Exists) return Reply(new { ok = true, removed = 0, bytes = 0, failed = 0 });
            if ((cache.Attributes & FileAttributes.ReparsePoint) != 0 || (root.Attributes & FileAttributes.ReparsePoint) != 0)
                return Reply(new { error = "unsafe_cache_path" }, 409);
            int removed = 0, failed = 0;
            long bytes = 0;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false };
            foreach (var file in root.EnumerateFiles("*", options))
            {
                if (!cacheExtensions.Contains(file.Extension)) continue;
                try { long size = file.Length; file.Delete(); bytes += size; removed++; }
                catch (FileNotFoundException) { }
                catch (IOException) { failed++; }
                catch (UnauthorizedAccessException) { failed++; }
            }
            Ops.InvalidateCacheBytes();
            return Reply(new { ok = failed == 0, removed, bytes, failed });
        }
        catch (IOException) { return Reply(new { error = "cache_reset_failed" }, 500); }
        catch (UnauthorizedAccessException) { return Reply(new { error = "cache_reset_failed" }, 500); }
        finally { Volatile.Write(ref clearingCache, 0); }
    }
}
