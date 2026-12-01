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
            if (latest != null && HomeDb.Now() - checkedAt < 120_000) return Reply(latest);
            var tmdb = RunCheck(Tmdb);
            var youtube = RunCheck(YouTube);
            var jacred = RunCheck(JacRed);
            var kinopub = RunCheck(KinoPub);
            await Task.WhenAll(tmdb, youtube, jacred, kinopub);
            checkedAt = HomeDb.Now();
            latest = new { checked_at = checkedAt, tmdb = tmdb.Result, youtube = youtube.Result, jacred = jacred.Result, kinopub = kinopub.Result };
            return Reply(latest);
        }
        finally { checkGate.Release(); }
    }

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

    static async Task<Check> KinoPub()
    {
        var cfg = KpStore.Load();
        var profiles = cfg["profiles"] as JObject;
        var tasks = new List<Task<Check>>();
        if (profiles != null)
            foreach (var profile in profiles.Properties())
                if (KpStore.HasToken(profile.Name)) tasks.Add(CheckKinoPub(profile.Name));
        if (tasks.Count == 0) return new("unconfigured", "Аккаунт не привязан");
        var results = await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(15));
        int ok = 0, expired = 0;
        foreach (var item in results)
            if (item.state == "ok") ok++; else if (item.state == "expired") expired++;
        if (ok == 0 && expired == results.Length) return new("degraded", "Срок подписки истёк");
        return new(ok == results.Length ? "ok" : ok > 0 ? "degraded" : "unavailable",
            "Аккаунтов с активной подпиской · " + ok + " из " + results.Length);
    }

    static Task<Check> CheckKinoPub(string profile) => RunCheck(async () =>
    {
        var token = await KpStore.Token(profile);
        if (string.IsNullOrEmpty(token)) return new("unavailable", "Нужна авторизация");
        var (status, body) = await KpStore.Send(HttpMethod.Get, KpStore.Api + "/v1/user", token);
        if (status != 200 || JObject.Parse(body)["user"]?["subscription"] is not JObject sub)
            return new("unavailable", "Данные аккаунта недоступны");
        long end = (long?)sub["end_time"] ?? 0;
        bool active = end > 0 ? end > DateTimeOffset.UtcNow.ToUnixTimeSeconds() : ((double?)sub["days"] ?? 0) > 0;
        return (bool?)sub["active"] != false && active ? new("ok", "Подписка активна") : new("expired", "Подписка истекла");
    });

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
