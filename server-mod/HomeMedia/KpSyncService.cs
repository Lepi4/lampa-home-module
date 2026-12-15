using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class KpSyncService
{
    static readonly string ConfigPath = Path.Combine(Directory.GetCurrentDirectory(), "database", "kp_sync.json");
    static readonly object syncLock = new();
    static readonly object configLock = new();
    static readonly Random rng = new();
    static readonly HttpClient client = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10), AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate })
    {
        Timeout = TimeSpan.FromSeconds(45)
    };

    static CancellationTokenSource loopCts;
    static bool running;
    static bool backfilled;
    static DateTime? lastRunUtc;
    static DateTime? lastSuccessUtc;
    static string lastError;
    static int lastPushedMaps;
    static int lastPushedItems;
    static int lastPulledMaps;
    static int lastPulledItems;

    const string KeyEpoch = "kp_sync_hub_epoch";
    const string KeyPulledSeq = "kp_sync_pulled_seq";
    const string KeyPushedSeq = "kp_sync_pushed_seq";
    const string KeyLastOkAt = "kp_sync_last_ok_utc";

    sealed class SyncConfig
    {
        public bool Enabled { get; set; }
        public string HubUrl { get; set; }
        public string PeerId { get; set; }
        public string Secret { get; set; }
        public int IntervalMinutes { get; set; } = 60;
    }

    static SyncConfig LoadConfig()
    {
        lock (configLock)
        {
            try
            {
                if (!File.Exists(ConfigPath)) return null;
                var j = JObject.Parse(File.ReadAllText(ConfigPath));
                var cfg = new SyncConfig
                {
                    Enabled = (bool?)j["enabled"] == true,
                    HubUrl = ((string)j["hub_url"] ?? "").TrimEnd('/'),
                    PeerId = ((string)j["peer_id"] ?? "").Trim(),
                    Secret = (string)j["secret"] ?? "",
                    IntervalMinutes = Math.Clamp((int?)j["interval_minutes"] ?? 60, 15, 1440)
                };
                if (!cfg.Enabled || string.IsNullOrEmpty(cfg.HubUrl) || string.IsNullOrEmpty(cfg.PeerId) || string.IsNullOrEmpty(cfg.Secret))
                    return null;
                return cfg;
            }
            catch { return null; }
        }
    }

    public static (int code, JObject body) UpdateConfig(string hubUrl, int? intervalMinutes)
    {
        string raw = (hubUrl ?? "").Trim();
        if (raw.Length == 0 || raw.Length > 256 || raw.Contains('%') || raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return (400, new JObject { ["error"] = "bad_hub_url" });
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && uri.Scheme != "http")
            || uri.HostNameType == UriHostNameType.Unknown
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || uri.AbsolutePath.Contains("//", StringComparison.Ordinal))
            return (400, new JObject { ["error"] = "bad_hub_url" });

        string path = uri.AbsolutePath.TrimEnd('/');
        if (path.Length > 0)
        {
            string[] segs = path.TrimStart('/').Split('/');
            if (segs.Length > 4 || segs.Any(s => !Regex.IsMatch(s, "^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)))
                return (400, new JObject { ["error"] = "bad_hub_url" });
            if (path.EndsWith("/v1/sync", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/v1/sync/pull", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith("/v1/sync/push", StringComparison.OrdinalIgnoreCase))
                return (400, new JObject { ["error"] = "bad_hub_url" });
        }

        if (intervalMinutes.HasValue && (intervalMinutes.Value < 15 || intervalMinutes.Value > 1440))
            return (400, new JObject { ["error"] = "bad_interval" });

        string cleanUrl = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/') + path;
        int savedInterval;
        lock (configLock)
        {
            if (!File.Exists(ConfigPath))
                return (409, new JObject { ["error"] = "not_configured" });
            JObject j;
            try { j = JObject.Parse(File.ReadAllText(ConfigPath)); }
            catch { return (409, new JObject { ["error"] = "not_configured" }); }
            if (string.IsNullOrWhiteSpace((string)j["peer_id"]) || string.IsNullOrWhiteSpace((string)j["secret"]))
                return (409, new JObject { ["error"] = "not_configured" });

            j["hub_url"] = cleanUrl;
            if (intervalMinutes.HasValue) j["interval_minutes"] = intervalMinutes.Value;
            savedInterval = Math.Clamp((int?)j["interval_minutes"] ?? 60, 15, 1440);

            string tmpPath = ConfigPath + ".tmp";
            byte[] payload = Encoding.UTF8.GetBytes(j.ToString(Formatting.Indented) + "\n");
            var opts = new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                Share = FileShare.None
            };
            if (!OperatingSystem.IsWindows())
                opts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmpPath, opts))
                fs.Write(payload, 0, payload.Length);
            File.Move(tmpPath, ConfigPath, overwrite: true);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(ConfigPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        SourceOperations.InvalidateCache();
        return (200, new JObject { ["ok"] = true, ["hub_url"] = cleanUrl, ["interval_minutes"] = savedInterval });
    }

    public static void Start()
    {
        lock (syncLock)
        {
            if (loopCts != null) return;
            loopCts = new CancellationTokenSource();
            var ct = loopCts.Token;
            _ = Task.Run(() => SyncLoop(ct), ct);
        }
    }

    public static void Stop()
    {
        CancellationTokenSource cts;
        lock (syncLock) { cts = loopCts; loopCts = null; }
        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    static DateTime? ReadSavedOkUtc()
    {
        string rawOk = HomeDb.Get(KeyLastOkAt);
        return DateTime.TryParse(rawOk, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : null;
    }

    static bool IsStale24h(SyncConfig cfg, DateTime? okAt)
        => cfg != null && okAt != null && (DateTime.UtcNow - okAt.Value).TotalHours > 24.0;

    public static JObject Status()
    {
        var cfg = LoadConfig();
        DateTime? savedOk = ReadSavedOkUtc();
        lock (syncLock)
        {
            var okAt = lastSuccessUtc ?? savedOk;
            bool stale24h = IsStale24h(cfg, okAt);
            return new JObject
            {
                ["configured"] = cfg != null,
                ["hub_url"] = cfg?.HubUrl,
                ["peer_id"] = cfg?.PeerId,
                ["interval_minutes"] = cfg?.IntervalMinutes ?? 60,
                ["running"] = running,
                ["hub_epoch"] = HomeDb.Get(KeyEpoch),
                ["pulled_seq"] = long.TryParse(HomeDb.Get(KeyPulledSeq), out long ps) ? ps : 0,
                ["pushed_seq"] = long.TryParse(HomeDb.Get(KeyPushedSeq), out long psh) ? psh : 0,
                ["last_run_at"] = lastRunUtc?.ToString("o", CultureInfo.InvariantCulture),
                ["last_success_at"] = okAt?.ToString("o", CultureInfo.InvariantCulture),
                ["stale_24h"] = stale24h,
                ["last_error"] = lastError,
                ["last_pushed_maps"] = lastPushedMaps,
                ["last_pushed_items"] = lastPushedItems,
                ["last_pulled_maps"] = lastPulledMaps,
                ["last_pulled_items"] = lastPulledItems
            };
        }
    }

    public static async Task<(string state, string detail)> ProbeHubAsync(CancellationToken ct = default)
    {
        var cfg = LoadConfig();
        if (cfg == null) return ("unconfigured", "Не настроен");
        string host = Uri.TryCreate(cfg.HubUrl, UriKind.Absolute, out var hubUri) && !string.IsNullOrEmpty(hubUri.Host)
            ? hubUri.Host : "хаб";
        long pulledSeq = long.TryParse(HomeDb.Get(KeyPulledSeq), out long ps) && ps > 0 ? ps : 0;
        DateTime? okAt;
        lock (syncLock) okAt = lastSuccessUtc ?? ReadSavedOkUtc();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(6));
        var sw = Stopwatch.StartNew();
        try
        {
            var (code, body) = await SendSignedAsync(cfg, "GET", $"/v1/sync/pull?since_seq={pulledSeq}&limit=1", null, timeoutCts.Token);
            sw.Stop();
            if (code == 404) return ("unavailable", $"{host} · отклонён (HMAC/маршрут, HTTP 404)");
            if (code != 200) return ("unavailable", $"{host} · HTTP {code}");
            var json = JObject.Parse(body);
            if (string.IsNullOrEmpty((string)json["hub_epoch"]))
                return ("unavailable", $"{host} · некорректный ответ хаба");
            if (IsStale24h(cfg, okAt))
                return ("degraded", $"{host} · {sw.ElapsedMilliseconds} мс · нет синка > 24 ч");
            return ("ok", $"{host} · {sw.ElapsedMilliseconds} мс · {cfg.PeerId}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ("unavailable", $"{host} · таймаут (> 6 с)");
        }
        catch (TimeoutException)
        {
            return ("unavailable", $"{host} · таймаут (> 6 с)");
        }
        catch (HttpRequestException)
        {
            return ("unavailable", $"{host} · недоступен");
        }
        catch (JsonException)
        {
            return ("unavailable", $"{host} · недоступен");
        }
    }

    public static Task<JObject> RunOnceNowAsync(CancellationToken ct = default) => RunCycleAsync(ct);

    static async Task SyncLoop(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(45), ct); } catch { return; }
        while (!ct.IsCancellationRequested)
        {
            var cfg = LoadConfig();
            if (cfg != null)
            {
                try { await RunCycleAsync(ct); } catch { }
            }
            int baseMin = cfg?.IntervalMinutes ?? 60;
            int jitterSec;
            lock (rng) jitterSec = rng.Next(-300, 301);
            var wait = TimeSpan.FromMinutes(baseMin) + TimeSpan.FromSeconds(jitterSec);
            if (wait < TimeSpan.FromMinutes(10)) wait = TimeSpan.FromMinutes(10);
            try { await Task.Delay(wait, ct); } catch { break; }
        }
    }

    static string Sign(string secret, string method, string pathAndQuery, long ts, byte[] rawBody)
    {
        string bodyHash = Convert.ToHexString(SHA256.HashData(rawBody)).ToLowerInvariant();
        string canonical = $"{method}\n{pathAndQuery}\n{ts}\n{bodyHash}";
        byte[] keyBytes = Encoding.UTF8.GetBytes(secret);
        byte[] msgBytes = Encoding.UTF8.GetBytes(canonical);
        return Convert.ToHexString(HMACSHA256.HashData(keyBytes, msgBytes)).ToLowerInvariant();
    }

    static async Task<(int code, string body)> SendSignedAsync(SyncConfig cfg, string method, string pathAndQuery, JObject payload, CancellationToken ct)
    {
        byte[] bodyBytes = Array.Empty<byte>();
        bool gzip = false;
        if (payload != null)
        {
            byte[] raw = Encoding.UTF8.GetBytes(payload.ToString(Formatting.None));
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(raw, 0, raw.Length);
            bodyBytes = ms.ToArray();
            gzip = true;
        }
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var fullUri = new Uri(cfg.HubUrl + pathAndQuery, UriKind.Absolute);
        string sig = Sign(cfg.Secret, method, fullUri.PathAndQuery, ts, bodyBytes);
        using var req = new HttpRequestMessage(new HttpMethod(method), fullUri);
        req.Headers.Add("X-KP-Sync-Peer", cfg.PeerId);
        req.Headers.Add("X-KP-Sync-Ts", ts.ToString(CultureInfo.InvariantCulture));
        req.Headers.Add("X-KP-Sync-Sig", sig);
        req.Headers.AcceptEncoding.ParseAdd("gzip");
        if (payload != null)
        {
            req.Content = new ByteArrayContent(bodyBytes);
            req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            if (gzip) req.Content.Headers.ContentEncoding.Add("gzip");
        }
        using var resp = await client.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        return ((int)resp.StatusCode, text);
    }

    static void EnsureBackfill()
    {
        if (backfilled) return;
        backfilled = true;
        try
        {
            var all = KpMap.ExportAllMapKeys();
            all.AddRange(KpItemStore.ExportAllItemEntities());
            HomeDb.BackfillSyncLog(all);
        }
        catch { }
    }

    static async Task<JObject> RunCycleAsync(CancellationToken ct)
    {
        var cfg = LoadConfig();
        if (cfg == null) return new JObject { ["ok"] = false, ["error"] = "not_configured" };
        lock (syncLock)
        {
            if (running) return new JObject { ["ok"] = false, ["error"] = "already_running" };
            running = true;
            lastRunUtc = DateTime.UtcNow;
            lastError = null;
        }

        int pushedMaps = 0, pushedItems = 0, pulledMaps = 0, pulledItems = 0;
        try
        {
            EnsureBackfill();

            // Сначала проверяем hub_epoch через лёгкий pull (limit=1), чтобы при откате/сбросе хаба сразу сбросить pushed_seq и восстановить хаб
            long pulledSeq = long.TryParse(HomeDb.Get(KeyPulledSeq), out long ps) ? ps : 0;
            long pushedSeq = long.TryParse(HomeDb.Get(KeyPushedSeq), out long psh) ? psh : 0;
            string savedEpoch = HomeDb.Get(KeyEpoch);

            var (probeCode, probeRaw) = await SendSignedAsync(cfg, "GET", $"/v1/sync/pull?since_seq={pulledSeq}&limit=1", null, ct);
            if (probeCode != 200) throw new HttpRequestException($"pull_probe_{probeCode}");
            var probeJson = JObject.Parse(probeRaw);
            string hubEpoch = (string)probeJson["hub_epoch"];
            if (!string.IsNullOrEmpty(hubEpoch) && savedEpoch != hubEpoch)
            {
                pulledSeq = 0;
                pushedSeq = 0;
                HomeDb.Set(KeyPulledSeq, "0");
                HomeDb.Set(KeyPushedSeq, "0");
                HomeDb.Set(KeyEpoch, hubEpoch);
                backfilled = false;
                EnsureBackfill();
            }

            // 1. Push local deltas in batches
            while (!ct.IsCancellationRequested)
            {
                var changes = HomeDb.GetSyncChanges(pushedSeq, 250);
                if (changes.Count == 0) break;
                var mapKeys = new List<string>();
                var itemsOut = new JArray();
                long batchMaxSeq = pushedSeq;
                foreach (var (ent, seq) in changes)
                {
                    if (seq > batchMaxSeq) batchMaxSeq = seq;
                    if (ent.StartsWith("map:", StringComparison.Ordinal)) mapKeys.Add(ent);
                    else if (ent.StartsWith("item:", StringComparison.Ordinal) && long.TryParse(ent.Substring(5), out long kpId) && kpId > 0)
                    {
                        var it = KpItemStore.ExportSyncedItem(kpId);
                        if (it != null) itemsOut.Add(it);
                    }
                }
                var mapsOut = KpMap.ExportSyncedMaps(mapKeys);
                if (mapsOut.Count > 0 || itemsOut.Count > 0)
                {
                    var body = new JObject { ["maps"] = mapsOut, ["items"] = itemsOut };
                    var (pushCode, pushRaw) = await SendSignedAsync(cfg, "POST", "/v1/sync/push", body, ct);
                    if (pushCode != 200) throw new HttpRequestException($"push_{pushCode}");
                    var pj = JObject.Parse(pushRaw);
                    string pEpoch = (string)pj["hub_epoch"];
                    if (!string.IsNullOrEmpty(pEpoch) && string.IsNullOrEmpty(HomeDb.Get(KeyEpoch)))
                        HomeDb.Set(KeyEpoch, pEpoch);
                    pushedMaps += mapsOut.Count;
                    pushedItems += itemsOut.Count;
                }
                pushedSeq = batchMaxSeq;
                HomeDb.Set(KeyPushedSeq, pushedSeq.ToString(CultureInfo.InvariantCulture));
            }

            // 2. Pull hub deltas in pages
            int anyItemApplied = 0;
            for (int page = 0; page < 200 && !ct.IsCancellationRequested; page++)
            {
                var (pullCode, pullRaw) = await SendSignedAsync(cfg, "GET", $"/v1/sync/pull?since_seq={pulledSeq}&limit=500", null, ct);
                if (pullCode != 200) throw new HttpRequestException($"pull_{pullCode}");
                var pj = JObject.Parse(pullRaw);
                string epoch = (string)pj["hub_epoch"];
                if (!string.IsNullOrEmpty(epoch) && HomeDb.Get(KeyEpoch) != epoch)
                {
                    HomeDb.Set(KeyEpoch, epoch);
                    pulledSeq = 0;
                    pushedSeq = 0;
                    HomeDb.Set(KeyPulledSeq, "0");
                    HomeDb.Set(KeyPushedSeq, "0");
                    backfilled = false;
                    EnsureBackfill();
                    break;
                }
                var mapsIn = pj["maps"] as JArray;
                var itemsIn = pj["items"] as JArray;
                KpMap.ImportSyncedMaps(mapsIn, out int am);
                KpItemStore.ImportSyncedItems(itemsIn, out int ai);
                pulledMaps += am;
                pulledItems += ai;
                anyItemApplied += ai;

                long nextSeq = (long?)pj["next_seq"] ?? pulledSeq;
                if (nextSeq > pulledSeq)
                {
                    pulledSeq = nextSeq;
                    HomeDb.Set(KeyPulledSeq, pulledSeq.ToString(CultureInfo.InvariantCulture));
                }
                if ((bool?)pj["has_more"] != true) break;
            }
            if (anyItemApplied > 0) AltsController.InvalidateKp();

            var nowUtc = DateTime.UtcNow;
            HomeDb.Set(KeyLastOkAt, nowUtc.ToString("o", CultureInfo.InvariantCulture));
            lock (syncLock)
            {
                lastSuccessUtc = nowUtc;
                lastPushedMaps = pushedMaps;
                lastPushedItems = pushedItems;
                lastPulledMaps = pulledMaps;
                lastPulledItems = pulledItems;
            }
            return new JObject
            {
                ["ok"] = true,
                ["pushed_maps"] = pushedMaps,
                ["pushed_items"] = pushedItems,
                ["pulled_maps"] = pulledMaps,
                ["pulled_items"] = pulledItems
            };
        }
        catch (Exception ex)
        {
            lock (syncLock) lastError = ex.GetType().Name + ": " + ex.Message;
            return new JObject { ["ok"] = false, ["error"] = ex.Message };
        }
        finally
        {
            lock (syncLock) running = false;
        }
    }
}

[AllowAnonymous]
public class KpSyncController : Controller
{
    static ActionResult Json(object o, int code = 200)
        => new ContentResult { Content = o is string s ? s : JsonConvert.SerializeObject(o), ContentType = "application/json; charset=utf-8", StatusCode = code };

    [HttpGet, Route("kp/sync/status")]
    public ActionResult Status()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        return Json(KpSyncService.Status());
    }

    [HttpPost, Route("kp/sync/now")]
    public async Task<ActionResult> SyncNow()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        var res = await KpSyncService.RunOnceNowAsync(HttpContext.RequestAborted);
        int code = (bool?)res["ok"] == true ? 200
            : (string)res["error"] == "already_running" ? 409
            : (string)res["error"] == "not_configured" ? 503 : 502;
        return Json(res, code);
    }

    [HttpPost, Route("kp/sync/config")]
    public async Task<ActionResult> SaveConfig()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        using var reader = new StreamReader(Request.Body);
        string raw = await reader.ReadToEndAsync();
        if (raw.Length > 4096) return Json(new { error = "body_too_large" }, 400);
        JObject body;
        try { body = JObject.Parse(raw); }
        catch { return Json(new { error = "invalid_json" }, 400); }
        int? interval = null;
        if (body["interval_minutes"] != null && body["interval_minutes"].Type != JTokenType.Null)
        {
            if (body["interval_minutes"].Type != JTokenType.Integer)
                return Json(new { error = "bad_interval" }, 400);
            interval = (int)body["interval_minutes"];
        }
        var (code, reply) = KpSyncService.UpdateConfig((string)body["hub_url"], interval);
        return Json(reply, code);
    }
}
