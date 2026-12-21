using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Веб-панель сервера и настройки устройств на сервере: профиль каждого устройства (качество, плеер, заставка, обои…) хранится в
// единой базе и применяется на устройстве при каждом запуске; менять можно и на самом устройстве (оно отправляет изменение на сервер).
// Защита изменяющих запросов от чужих сайтов: адрес сервера в домашней сети известен любому сайту, открытому в браузере в этой сети,
// и простая GET-ссылка могла бы удалить профиль или очистить данные. Браузер не позволяет сайту подделать заголовок User-Agent,
// поэтому наши приложения (Lampa — «lampa_client», оболочка — «McShell») проходят, а запросы со сторонних страниц — нет.
public static class Guard
{
    public static bool Ok(Microsoft.AspNetCore.Http.HttpRequest r)
    {
        try
        {
            string ua = r.Headers["User-Agent"].ToString();
            bool ours = ua.Contains("lampa_client") || ua.Contains("McShell");
            string site = r.Headers["Sec-Fetch-Site"].ToString();
            string origin = r.Headers["Origin"].ToString();
            bool foreign = site == "cross-site" || site == "same-site";
            if (origin.Length > 0 && origin != "null")
            {
                var u = new Uri(origin);
                if (!string.Equals(u.Authority, r.Host.Value, StringComparison.OrdinalIgnoreCase)) foreign = true;
            }
            if (foreign && !ours) return false;
            var ip = r.HttpContext.Connection.RemoteIpAddress;
            if (ip == null) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (System.Net.IPAddress.IsLoopback(ip)) return true;
            var b = ip.GetAddressBytes();
            if (b.Length == 4) return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
            return b[0] == 0xfe || b[0] == 0xfc || b[0] == 0xfd;      // link-local и ULA
        }
        catch { return false; }
    }

    public static bool AdminWrite(HttpRequest r, HttpContext ctx)
        => Ok(r) && (!Profiles.Enabled || Profiles.FromRequest(ctx)?.Admin == true);
}

public static class DeviceStore
{
    static readonly Regex idRx = new("^[0-9A-Za-z_-]{3,40}$");
    // допустимые настройки устройства: ключ → (проверка значения)
    public static readonly string[] ThemeIds = {
        "off", "auto", "christmas", "winter_snow", "frost_crystal", "aurora", "cozy_fireplace",
        "spring_leaves", "sakura", "summer_glare", "fireflies", "ocean_breeze",
        "autumn_leaves", "rain_window", "mist", "cinema_gold", "starlight",
        "neon_vapor", "cyber_grid", "velvet_minimal"
    };
    public static string NormalizeTheme(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        return ThemeIds.Contains(s) ? s : "off";
    }
    public static readonly string[] ThemeFxModes = { "auto", "on", "off" };
    public static string NormalizeThemeFx(string raw)
    {
        string s = (raw ?? "").Trim().ToLowerInvariant();
        return ThemeFxModes.Contains(s) ? s : "auto";
    }
    public static readonly string[] Keys = { "maxh", "saver", "wall", "theme", "themefx", "hidel", "auto", "engine", "buf", "font", "alpha", "afr", "kpprof", "viewer", "mc_yt", "mc_vk", "mc_wr", "mc_ym", "mc_src", "ytprof", "mc_auto", "mc_info", "vodbuf", "mc_top", "mc_topnew", "mc_toprate", "version", "mc_clock" };

    public static int CombineCap(int devCap, int queryCap)
    {
        if (devCap >= 2160) devCap = 0;
        if (queryCap >= 2160) queryCap = 0;
        if (devCap > 0 && queryCap > 0) return Math.Min(devCap, queryCap);
        return devCap > 0 ? devCap : queryCap > 0 ? queryCap : 0;
    }

    public static int EffectiveMaxHeight(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return 0;
        try
        {
            return HomeDb.With(c =>
            {
                var q = HomeDb.Query(c, "SELECT cfg FROM devices WHERE id=@i", ("@i", deviceId));
                if (q.Count > 0)
                {
                    var cfg = JObject.Parse((string)q[0][0] ?? "{}");
                    if (cfg.Property("maxh") != null && cfg["maxh"].Type != JTokenType.Null)
                    {
                        if (int.TryParse(cfg["maxh"].ToString().Trim(), out int mh))
                            return mh <= 0 || mh >= 2160 ? 0 : mh;
                    }
                    if (cfg["playback"] is JObject pb && pb["max_height"] != null && int.TryParse(pb["max_height"].ToString().Trim(), out int pbh) && pbh > 0)
                        return pbh >= 2160 ? 0 : pbh;
                }
                var dq = HomeDb.Query(c, "SELECT max_height FROM kp_device_quality WHERE device=@i", ("@i", deviceId));
                if (dq.Count > 0 && dq[0][0] is not DBNull)
                {
                    int kh = Convert.ToInt32(dq[0][0]);
                    return kh <= 0 || kh >= 2160 ? 0 : kh;
                }
                return 0;
            });
        }
        catch { return 0; }
    }

    public static void SetQualitySync(string dev, int maxHeight)
    {
        if (!ValidId(dev)) return;
        int norm = maxHeight <= 0 || maxHeight >= 2160 ? 0 : maxHeight;
        string maxhStr = norm == 0 ? "0" : norm.ToString();
        int pbMax = norm == 0 ? 2160 : norm;
        HomeDb.With(c =>
        {
            HomeDb.Exec(c, "INSERT INTO devices(id,name,seen,cfg) VALUES(@i,'',@s,'{}') ON CONFLICT(id) DO NOTHING",
                ("@i", dev), ("@s", HomeDb.Now()));
            var rows = HomeDb.Query(c, "SELECT cfg FROM devices WHERE id=@i", ("@i", dev));
            var cfg = rows.Count > 0 ? JObject.Parse((string)rows[0][0] ?? "{}") : new JObject();
            cfg["maxh"] = maxhStr;
            if (cfg["playback"] is not JObject pb) { pb = new JObject(); cfg["playback"] = pb; }
            pb["max_height"] = pbMax;
            HomeDb.Exec(c, "UPDATE devices SET cfg=@c WHERE id=@i", ("@c", cfg.ToString(Formatting.None)), ("@i", dev));
            var bound = HomeDb.Query(c, "SELECT 1 FROM kp_chrome_binding WHERE device=@i", ("@i", dev));
            if (bound.Count > 0 && (norm == 0 || norm == 1080 || norm == 2160))
                HomeDb.Exec(c, @"INSERT INTO kp_device_quality(device,max_height) VALUES(@i,@h)
                    ON CONFLICT(device) DO UPDATE SET max_height=excluded.max_height", ("@i", dev), ("@h", norm));
        });
    }

    public static bool ValidId(string id) => !string.IsNullOrEmpty(id) && idRx.IsMatch(id);

    public static JObject Hello(string dev, string name, string init)
    {
        return HomeDb.With(c =>
        {
            var q = HomeDb.Query(c, "SELECT cfg, seen FROM devices WHERE id=@i", ("@i", dev));
            long prevSeen = q.Count > 0 ? Convert.ToInt64(q[0][1] is DBNull ? 0 : q[0][1]) : 0;
            JObject cfg = q.Count > 0 ? JObject.Parse((string)q[0][0] ?? "{}") : new JObject();
            JObject initObj = null;
            if (!string.IsNullOrEmpty(init)) try { initObj = JObject.Parse(init); } catch { }
            string ver = initObj?["version"] != null ? initObj["version"].ToString() : null;
            if (q.Count == 0 && initObj != null)
            {
                // новое устройство: запоминаем его текущие настройки, чтобы панель показывала реальное состояние
                foreach (var p in initObj.Properties())
                    if (Keys.Contains(p.Name) && p.Value.Type != JTokenType.Null)
                        cfg[p.Name] = p.Name == "theme" ? NormalizeTheme(p.Value.ToString()) : p.Name == "themefx" ? NormalizeThemeFx(p.Value.ToString()) : p.Value.ToString();
            }
            HomeDb.Exec(c, @"INSERT INTO devices(id,name,seen,cfg) VALUES(@i,@n,@s,@c)
                             ON CONFLICT(id) DO UPDATE SET
                             name=CASE WHEN @n<>'' THEN @n ELSE devices.name END,
                             seen=@s,
                             cfg=CASE WHEN @ver IS NULL THEN devices.cfg
                                      ELSE json_set(COALESCE(devices.cfg,'{}'),'$.version',@ver) END",
                ("@i", dev), ("@n", name ?? ""), ("@s", HomeDb.Now()), ("@c", cfg.ToString(Formatting.None)), ("@ver", string.IsNullOrEmpty(ver) ? null : ver));
            var q2 = HomeDb.Query(c, "SELECT cfg FROM devices WHERE id=@i", ("@i", dev));
            var ready = q2.Count > 0 ? JObject.Parse((string)q2[0][0] ?? "{}") : cfg;
            if (ready.Property("maxh") == null || ready["maxh"].Type == JTokenType.Null)
            {
                int eff = EffectiveMaxHeight(dev);
                if (eff > 0) ready["maxh"] = eff.ToString();
            }
            bool woke = prevSeen <= 0 || HomeDb.Now() - prevSeen > 15 * 60 * 1000;
            if (woke && !KpBrowser.ManagedCapture)
            {
                string prof = (string)ready["kpprof"];
                if (!string.IsNullOrEmpty(prof)) KpBridge.BoxOn(prof);
            }
            return ready;
        });
    }

    public static void Set(string dev, string key, string value)
    {
        if (!ValidId(dev) || !Keys.Contains(key)) return;
        if (key == "mc_clock" && value != null && value != "0" && value != "1") return;
        if (key == "theme" && value != null) value = NormalizeTheme(value);
        if (key == "themefx" && value != null) value = NormalizeThemeFx(value);
        if (value != null && value.Length > 200) value = value.Substring(0, 200);
        string path = "$." + key;
        HomeDb.With(c =>
        {
            HomeDb.Exec(c, "INSERT INTO devices(id,name,seen,cfg) VALUES(@i,'',@s,'{}') ON CONFLICT(id) DO NOTHING",
                ("@i", dev), ("@s", HomeDb.Now()));
            if (value == null)
                HomeDb.Exec(c, "UPDATE devices SET cfg=json_remove(COALESCE(cfg,'{}'), @p) WHERE id=@i",
                    ("@p", path), ("@i", dev));
            else
                HomeDb.Exec(c, "UPDATE devices SET cfg=json_set(COALESCE(cfg,'{}'), @p, @v) WHERE id=@i",
                    ("@p", path), ("@v", value), ("@i", dev));
        });
    }

    // Keep the administrator's label separate from the model reported by hello.
    // An empty label restores the automatic device name.
    public static bool Rename(string dev, string name)
    {
        return HomeDb.With(c =>
        {
            var rows = HomeDb.Query(c, "SELECT cfg FROM devices WHERE id=@i", ("@i", dev));
            if (rows.Count == 0) return false;
            if (string.IsNullOrEmpty(name))
                HomeDb.Exec(c, "UPDATE devices SET cfg=json_remove(COALESCE(cfg,'{}'), '$.display_name') WHERE id=@i", ("@i", dev));
            else
                HomeDb.Exec(c, "UPDATE devices SET cfg=json_set(COALESCE(cfg,'{}'), '$.display_name', @v) WHERE id=@i",
                    ("@v", name.Length > 200 ? name.Substring(0, 200) : name), ("@i", dev));
            return true;
        });
    }

    // Приставка шлёт hello раз в минуту, пока Лампа открыта. Четверть часа без hello — устройство выключено.
    public static List<string> AwakeKpProfiles(long withinMs = 15 * 60 * 1000)
    {
        long now = HomeDb.Now();
        return HomeDb.With(c =>
        {
            var names = new HashSet<string>();
            foreach (var r in HomeDb.Query(c, "SELECT seen, cfg FROM devices"))
            {
                long seen = Convert.ToInt64(r[0] is DBNull ? 0 : r[0]);
                if (seen <= 0 || now - seen > withinMs) continue;
                string prof = (string)JObject.Parse((string)r[1] ?? "{}")["kpprof"];
                if (!string.IsNullOrEmpty(prof)) names.Add(prof);
            }
            return names.ToList();
        });
    }

    public static JArray List()
        => HomeDb.With(c =>
        {
            var arr = new JArray();
            foreach (var r in HomeDb.Query(c, "SELECT id,name,seen,cfg FROM devices ORDER BY seen DESC"))
            {
                var cfg = JObject.Parse((string)r[3] ?? "{}");
                string model = r[1] as string ?? "", label = (string)cfg["display_name"];
                arr.Add(new JObject { ["id"] = (string)r[0], ["name"] = string.IsNullOrEmpty(label) ? model : label,
                    ["model"] = model, ["custom_name"] = label ?? "", ["seen"] = Convert.ToInt64(r[2]), ["version"] = (string)cfg["version"], ["cfg"] = cfg });
            }
            return arr;
        });
}

public static class CubCollections
{
    static readonly SemaphoreSlim listLock = new(1, 1);
    static readonly SemaphoreSlim pageLock = new(1, 1);
    static JArray listCache;
    static DateTime listAt;
    static DateTime listFailAt;
    static readonly Dictionary<string, (JObject data, DateTime at)> pageCache = new();
    static readonly Dictionary<string, DateTime> pageFailAt = new();

    static string Domain()
    {
        try
        {
            string initPath = Path.Combine(Directory.GetCurrentDirectory(), "init.conf");
            if (File.Exists(initPath))
            {
                string d = ((string)JObject.Parse(File.ReadAllText(initPath))["cub"]?["domain"] ?? "").Trim();
                if (!string.IsNullOrEmpty(d)) return d;
            }
        }
        catch { }
        return "cub.red";
    }

    static string ProxyUrl()
    {
        try { return NetworkProxy.Resolve(NetworkProxy.Load(), "cub"); }
        catch { return ""; }
    }

    static async Task<JObject> FetchJsonAsync(string url)
    {
        string proxy = ProxyUrl();
        using var handler = new SocketsHttpHandler
        {
            Proxy = NetworkProxy.Web(proxy),
            UseProxy = proxy.Length > 0,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(6)
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(12) };
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("User-Agent", "HomeMedia/1.0");
        using var resp = await client.SendAsync(req);
        if ((int)resp.StatusCode != 200) return null;
        string raw = await resp.Content.ReadAsStringAsync();
        if (string.IsNullOrWhiteSpace(raw) || raw.TrimStart().StartsWith("<")) return null;
        return JObject.Parse(raw);
    }

    public static async Task<JArray> GetListAsync()
    {
        if (listCache != null && DateTime.UtcNow - listAt < TimeSpan.FromMinutes(60))
            return (JArray)listCache.DeepClone();
        if (DateTime.UtcNow - listFailAt < TimeSpan.FromSeconds(60))
            return listCache != null ? (JArray)listCache.DeepClone() : null;

        await listLock.WaitAsync();
        try
        {
            if (listCache != null && DateTime.UtcNow - listAt < TimeSpan.FromMinutes(60))
                return (JArray)listCache.DeepClone();
            if (DateTime.UtcNow - listFailAt < TimeSpan.FromSeconds(60))
                return listCache != null ? (JArray)listCache.DeepClone() : null;

            string dom = Domain();
            var merged = new JArray();
            var seen = new HashSet<long>();
            foreach (string cat in new[] { "new", "top" })
            {
                JObject json = null;
                try { json = await FetchJsonAsync($"https://{dom}/api/collections/list?category={cat}"); } catch { }
                var arr = json?["results"] as JArray;
                if (arr == null) continue;
                foreach (var item in arr.Children<JObject>())
                {
                    if (!long.TryParse((string)item["id"], out long cid) || cid <= 0 || !seen.Add(cid)) continue;
                    string title = ((string)item["title"] ?? "").Trim();
                    if (title.Length == 0) continue;
                    if (char.IsLower(title[0])) title = char.ToUpper(title[0]) + title.Substring(1);
                    string bp = ((string)item["backdrop_path"] ?? (string)item["poster_path"] ?? (string)item["img"] ?? "").Trim();
                    var tmdbMatch = Regex.Match(bp, @"^https?://(?:image\.tmdb\.org|imagetmdb\.com)/t/p/[^/]+(/.+)$", RegexOptions.IgnoreCase);
                    if (tmdbMatch.Success) bp = tmdbMatch.Groups[1].Value;
                    else if (bp.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || bp.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) bp = "";
                    merged.Add(new JObject
                    {
                        ["id"] = cid,
                        ["title"] = title,
                        ["backdrop_path"] = bp,
                        ["items_count"] = (int?)item["items_count"] ?? 0,
                        ["username"] = (string)item["username"] ?? "",
                        ["is_collection"] = true,
                        ["media_type"] = "collection"
                    });
                    if (merged.Count >= 40) break;
                }
                if (merged.Count >= 40) break;
            }

            if (merged.Count == 0)
            {
                listFailAt = DateTime.UtcNow;
                return listCache != null ? (JArray)listCache.DeepClone() : null;
            }

            long firstId = (long)merged[0]["id"];
            var probe = await GetItemsAsync(firstId, 1);
            if (probe == null)
            {
                listFailAt = DateTime.UtcNow;
                return listCache != null ? (JArray)listCache.DeepClone() : null;
            }

            // Backfill missing/non-TMDB cover paths from first item (up to 8 collections per cache refresh)
            int backfilled = 0;
            foreach (var col in merged.Children<JObject>())
            {
                if (!string.IsNullOrEmpty((string)col["backdrop_path"])) continue;
                if (backfilled >= 8) break;
                long cid = (long)col["id"];
                JObject items = cid == firstId ? probe : null;
                if (items == null)
                {
                    try { items = await GetItemsAsync(cid, 1); } catch { }
                    backfilled++;
                }
                var firstWithImg = (items?["results"] as JArray)?.Children<JObject>()
                    .FirstOrDefault(x => !string.IsNullOrEmpty((string)x["backdrop_path"]) || !string.IsNullOrEmpty((string)x["poster_path"]));
                if (firstWithImg != null)
                {
                    string fb = ((string)firstWithImg["backdrop_path"] ?? (string)firstWithImg["poster_path"] ?? "").Trim();
                    if (fb.StartsWith("/")) col["backdrop_path"] = fb;
                }
            }

            listCache = merged;
            listAt = DateTime.UtcNow;
            return (JArray)listCache.DeepClone();
        }
        finally
        {
            listLock.Release();
        }
    }

    public static async Task<JObject> GetItemsAsync(long id, int page)
    {
        if (id < 1 || id > 999999999) return null;
        page = Math.Clamp(page, 1, 20);
        string key = id + ":" + page;

        await pageLock.WaitAsync();
        try
        {
            if (pageCache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.at < TimeSpan.FromMinutes(60))
                return (JObject)hit.data.DeepClone();
            if (pageFailAt.TryGetValue(key, out var failAt) && DateTime.UtcNow - failAt < TimeSpan.FromSeconds(60))
                return pageCache.TryGetValue(key, out hit) ? (JObject)hit.data.DeepClone() : null;
        }
        finally
        {
            pageLock.Release();
        }

        string dom = Domain();
        JObject fetched = null;
        try { fetched = await FetchJsonAsync($"https://tmdb.{dom}/collections/{id}?page={page}&email="); } catch { }
        var rawResults = fetched?["results"] as JArray;
        if (rawResults == null)
        {
            await pageLock.WaitAsync();
            try
            {
                pageFailAt[key] = DateTime.UtcNow;
                if (pageFailAt.Count > 2000)
                {
                    foreach (var old in pageFailAt.OrderBy(x => x.Value).Take(400).Select(x => x.Key).ToList())
                        pageFailAt.Remove(old);
                }
                return pageCache.TryGetValue(key, out var hit) ? (JObject)hit.data.DeepClone() : null;
            }
            finally { pageLock.Release(); }
        }

        var normalized = new JArray();
        foreach (var card in rawResults.Children<JObject>())
        {
            var copy = (JObject)card.DeepClone();
            copy["source"] = "tmdb";
            if ((string)copy["media_type"] is not ("movie" or "tv"))
                copy["media_type"] = (copy["name"] != null || copy["first_air_date"] != null || copy["number_of_seasons"] != null) ? "tv" : "movie";
            normalized.Add(copy);
        }
        int totalPages = Math.Clamp((int?)fetched["total_pages"] ?? 1, 1, 20);
        var result = new JObject { ["results"] = normalized, ["page"] = page, ["total_pages"] = totalPages };

        await pageLock.WaitAsync();
        try
        {
            pageFailAt.Remove(key);
            pageCache[key] = (result, DateTime.UtcNow);
            if (pageCache.Count > 200)
            {
                foreach (var oldKey in pageCache.Where(kv => DateTime.UtcNow - kv.Value.at > TimeSpan.FromMinutes(90)).Select(kv => kv.Key).ToList())
                    pageCache.Remove(oldKey);
            }
            return (JObject)result.DeepClone();
        }
        finally { pageLock.Release(); }
    }

    static readonly SemaphoreSlim testGate = new(1, 1);

    public static object Status()
    {
        listLock.Wait();
        try
        {
            pageLock.Wait();
            try
            {
                var now = DateTime.UtcNow;
                return new
                {
                    domain = Domain(),
                    list_cached = listCache != null,
                    list_count = listCache?.Count ?? 0,
                    list_age_s = listCache != null && listAt != DateTime.MinValue ? (long?)Math.Round((now - listAt).TotalSeconds) : null,
                    list_fail_age_s = listFailAt != DateTime.MinValue ? (long?)Math.Round((now - listFailAt).TotalSeconds) : null,
                    pages_cached = pageCache.Count,
                    page_fails = pageFailAt.Count
                };
            }
            finally { pageLock.Release(); }
        }
        finally { listLock.Release(); }
    }

    public static void Clear()
    {
        listLock.Wait();
        try
        {
            pageLock.Wait();
            try
            {
                listCache = null;
                listAt = DateTime.MinValue;
                listFailAt = DateTime.MinValue;
                pageCache.Clear();
                pageFailAt.Clear();
            }
            finally { pageLock.Release(); }
        }
        finally { listLock.Release(); }
    }

    static async Task<(bool ok, int status, bool cfRay, long ms, int count, string firstId, string error)> ProbeCubUrlAsync(string url, string proxy, System.Threading.CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            using var handler = new SocketsHttpHandler
            {
                Proxy = NetworkProxy.Web(proxy),
                UseProxy = !string.IsNullOrWhiteSpace(proxy),
                AllowAutoRedirect = false,
                ConnectTimeout = TimeSpan.FromSeconds(6)
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "HomeMedia/1.0");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await client.SendAsync(req, ct);
            int code = (int)resp.StatusCode;
            bool cfRay = resp.Headers.Contains("cf-ray");
            string body = await resp.Content.ReadAsStringAsync(ct);
            sw.Stop();
            if (code != 200 || string.IsNullOrWhiteSpace(body) || body.TrimStart().StartsWith("<"))
                return (false, code, cfRay, sw.ElapsedMilliseconds, 0, null, code == 403 && cfRay ? "cloudflare_403" : "http_" + code);
            var j = JObject.Parse(body);
            var arr = j["results"] as JArray;
            int cnt = arr?.Count ?? 0;
            string fid = null;
            if (cnt > 0 && arr[0] is JObject first) fid = first["id"]?.ToString();
            return (arr != null && cnt > 0, code, cfRay, sw.ElapsedMilliseconds, cnt, fid, arr == null ? "bad_json" : null);
        }
        catch (OperationCanceledException) { return (false, 0, false, sw.ElapsedMilliseconds, 0, null, "timeout"); }
        catch (Exception ex) { return (false, 0, false, sw.ElapsedMilliseconds, 0, null, ex.GetType().Name); }
    }

    public static async Task<(bool busy, object result)> TestAsync(System.Threading.CancellationToken ct)
    {
        if (!await testGate.WaitAsync(0, ct)) return (true, null);
        try
        {
            string dom = Domain();
            string proxy = ProxyUrl();
            string listUrl = $"https://{dom}/api/collections/list?category=new";
            var l = await ProbeCubUrlAsync(listUrl, proxy, ct);
            string firstId = l.firstId;
            if (string.IsNullOrEmpty(firstId))
            {
                listLock.Wait();
                try
                {
                    if (listCache != null && listCache.Count > 0 && listCache[0] is JObject c0)
                        firstId = c0["id"]?.ToString();
                }
                finally { listLock.Release(); }
            }
            bool itemsOk = false, skipped = true;
            string itemsUrl = null, itemsErr = null;
            int itemsStatus = 0, itemsCount = 0;
            bool itemsCf = false;
            long itemsMs = 0;
            if (!string.IsNullOrEmpty(firstId) && long.TryParse(firstId, out long fid) && fid > 0)
            {
                skipped = false;
                itemsUrl = $"https://tmdb.{dom}/collections/{fid}?page=1&email=";
                var it = await ProbeCubUrlAsync(itemsUrl, proxy, ct);
                itemsOk = it.ok;
                itemsStatus = it.status;
                itemsCf = it.cfRay;
                itemsMs = it.ms;
                itemsCount = it.count;
                itemsErr = it.error;
            }
            return (false, new
            {
                ok = l.ok && itemsOk,
                domain = dom,
                proxy_used = !string.IsNullOrWhiteSpace(proxy),
                list = new { url = listUrl, ok = l.ok, status = l.status, cf_ray = l.cfRay, ms = l.ms, count = l.count, first_id = firstId, error = l.error },
                items = new { url = itemsUrl, ok = itemsOk, status = itemsStatus, cf_ray = itemsCf, ms = itemsMs, count = itemsCount, skipped, error = itemsErr }
            });
        }
        finally { testGate.Release(); }
    }
}

[ProfileResult]
public class PanelController : BaseController
{
    static ActionResult Json(object o, int code = 200) => new ContentResult
    {
        Content = o is string s ? s : JsonConvert.SerializeObject(o),
        ContentType = "application/json; charset=utf-8",
        StatusCode = code
    };

    static readonly string wallDir = Path.Combine(Directory.GetCurrentDirectory(), "database", "wallpapers");

    // ----- сама страница -----
    [HttpGet, AllowAnonymous]
    [Route("home")]
    public ActionResult Page()
    {
        // Панель открывают из браузера без сеанса приставки. Если у основного профиля нет ПИН, сеанс выдаётся здесь:
        // иначе все /home/* отвечают 401 и страница остаётся пустой. С заданным ПИН вход идёт через /profiles.
        // A browser has no Lampa device session. Do not rely on AsyncLocal
        // state here: it is empty on a fresh request even when another request
        // handled the same page. A missing cookie is the reliable boundary.
        if (Profiles.Enabled)
        {
            var current = Profiles.FromRequest(HttpContext);
            if (current == null)
            {
                var admin = Profiles.Get(Profiles.DefaultId);
                if (admin != null && (bool)admin["is_admin"] && !(bool)admin["is_child"] && !(bool)admin["archived"] && string.IsNullOrEmpty((string)admin["pin_hash"]) && Guard.Ok(Request))
                {
                    string device = Profiles.BrowserDevice(HttpContext);
                    var session = Profiles.CreateSession((string)admin["id"], device, Guid.NewGuid().ToString("N"));
                    Profiles.SetSessionCookie(HttpContext, session.token);
                }
            }
        }
        string dir = string.IsNullOrEmpty(ModInit.modpath) ? "/opt/lampac/mods/HomeMedia" : ModInit.modpath;
        string html = System.IO.File.ReadAllText(Path.Combine(dir, "panel.html")).Replace("{localhost}", host);
        Response.Headers["Cache-Control"] = "no-store";
        return ContentTo(html, "text/html; charset=utf-8");
    }

    // A browser opening the panel has no Lampa bridge and therefore cannot
    // bootstrap through ProfileRuntime. Provide the same local-network login
    // as an explicit request so cookie handling is independent of page caching
    // and AsyncLocal request state.
    [HttpGet, AllowAnonymous]
    [Route("home/admin/session")]
    public ActionResult BrowserSession()
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        var current = Profiles.FromRequest(HttpContext);
        if (current != null) return current.Admin ? Json(new { ok = true, profile = current.Id }) : Json(new { error = "session_required" }, 401);
        var admin = Profiles.Get(Profiles.DefaultId);
        if (admin == null || !(bool)admin["is_admin"] || (bool)admin["is_child"] || (bool)admin["archived"] || !string.IsNullOrEmpty((string)admin["pin_hash"]))
            return Json(new { error = "session_required" }, 401);
        string device = Profiles.BrowserDevice(HttpContext);
        var session = Profiles.CreateSession((string)admin["id"], device, Guid.NewGuid().ToString("N"));
        Profiles.SetSessionCookie(HttpContext, session.token);
        return Json(new { ok = true, profile = (string)admin["id"] });
    }

    // ----- состояние -----
    [HttpGet, AllowAnonymous]
    [Route("home/stats")]
    public ActionResult Stats()
    {
        var (tl, bm, wl, hid, au) = HomeDb.Counts();
        long dbSize = 0;
        try { dbSize = new FileInfo(Path.Combine(Directory.GetCurrentDirectory(), "database", "home.db")).Length; } catch { }
        return Json(new
        {
            timeline = tl, bookmarks = bm, watchlist = wl, hidden = hid, audio = au,
            devices = DeviceStore.List().Count, db_bytes = dbSize,
            bridge_last = KpBridge.LastRun == default ? (DateTime?)null : KpBridge.LastRun, bridge_result = KpBridge.LastResult,
            server_time = DateTime.UtcNow
        });
    }

    // ----- Lampa Media Center: опознание сервера и конфигурация оболочки -----
    static string ServerId()
    {
        string id = HomeDb.Get("server_id");
        if (string.IsNullOrEmpty(id)) { id = Guid.NewGuid().ToString("N").Substring(0, 12); HomeDb.Set("server_id", id); }
        return id;
    }

    // по этому ответу приложение узнаёт сервер при автопоиске в локальной сети и получает профили воспроизведения
    [HttpGet, AllowAnonymous]
    [Route("home/whoami")]
    public ActionResult WhoAmI()
    {
        var cfg = KpStore.Load();
        var profiles = ((JObject)cfg["profiles"]).Properties().Select(pr => new
        {
            id = pr.Name,
            label = (string)pr.Value["label"],
            authorized = KpStore.HasToken(pr.Name),
            maxh = pr.Name == "uhd" ? 2160 : 1080
        });
        string name = HomeDb.Get("server_name");
        return Json(new { app = "lampa-home", name = string.IsNullOrEmpty(name) ? "Lampa Media Center" : name, id = ServerId(), version = 1, profiles });
    }

    // Страница-«посев»: оболочка загружает её скрытой рамкой, чтобы записать стартовые настройки в хранилище Lampa
    // (того же источника, что и сама Lampa) и она не показывала приветственный мастер выбора языка.
    [HttpGet, AllowAnonymous]
    [Route("mc/seed")]
    public ActionResult McSeed(string lang = "ru", string prof = "main")
    {
        lang = Regex.IsMatch(lang ?? "", "^[a-z]{2}$") ? lang : "ru";
        prof = Regex.IsMatch(prof ?? "", "^[A-Za-z0-9_-]{1,32}$") ? prof : "main";
        string html = "<!doctype html><meta charset=utf-8><script>(function(){try{" +
            "if(!localStorage.getItem('language'))localStorage.setItem('language','" + lang + "');" +
            "var k=JSON.parse(localStorage.getItem('kp_pref_v1')||'{}');if(!k.profile){k.profile='" + prof + "';localStorage.setItem('kp_pref_v1',JSON.stringify(k));}" +
            "}catch(e){}try{parent.postMessage('mc-seed-done','*')}catch(e){}})();</script>";
        return ContentTo(html, "text/html; charset=utf-8");
    }

    // поиск для оболочки: фильмы и сериалы TMDB (по-русски), две страницы
    // type: movie | tv | anime (пусто — всё); from/to — годы выхода; country: all (без Индии и Турции), ru, foreign (без Индии и Турции), any (без исключений); minr — минимальный рейтинг
    static readonly HashSet<string> IndTurLang = new() { "hi", "ta", "te", "ml", "kn", "bn", "mr", "pa", "gu", "ur", "or", "as", "tr" };
    static readonly HashSet<string> IndTurCountry = new() { "IN", "TR" };

    static bool PassFilter(JObject r, string type, int from, int to, string country, double minr)
    {
        string t = (string)r["media_type"], lang = ((string)r["original_language"] ?? "").ToLowerInvariant();
        var genres = ((JArray)r["genre_ids"] ?? new JArray()).Select(x => (int)x).ToList();
        var oc = ((JArray)r["origin_country"] ?? new JArray()).Select(x => (string)x).ToList();
        bool anime = genres.Contains(16) && lang == "ja";
        if (type == "movie" && t != "movie") return false;
        if (type == "tv" && (t != "tv" || anime)) return false;
        if (type == "anime" && !anime) return false;
        string ds = (string)r["release_date"] ?? (string)r["first_air_date"] ?? "";
        if ((from > 0 || to > 0))
        {
            if (!int.TryParse(ds.Length >= 4 ? ds.Substring(0, 4) : "", out int y)) return false;
            if (from > 0 && y < from) return false;
            if (to > 0 && y > to) return false;
        }
        if (minr > 0 && ((double?)r["vote_average"] ?? 0) < minr) return false;
        bool indtur = IndTurLang.Contains(lang) || oc.Any(IndTurCountry.Contains);
        bool ru = lang == "ru" || oc.Contains("RU") || oc.Contains("SU");
        switch (country)
        {
            case "ru": if (!ru) return false; break;
            case "foreign": if (ru || indtur) return false; break;
            case "any": break;
            default: if (indtur) return false; break;
        }
        return true;
    }

    [HttpGet, AllowAnonymous]
    [Route("home/search")]
    public async Task<ActionResult> Search(string q = null, string type = "", int from = 0, int to = 0, string country = "all", double minr = 0)
    {
        if (string.IsNullOrWhiteSpace(q) || q.Length > 100) return Json(new { results = new JArray() });
        var all = new JArray();
        bool filtered = !string.IsNullOrEmpty(type) || from > 0 || to > 0 || minr > 0 || country != "any";
        try
        {
            string enc = Uri.EscapeDataString(q.Trim());
            var pages = await Task.WhenAll(new[] { 1, 2, 3 }.Select(pg => KpMap.TmdbRaw($"search/multi?query={enc}&language=ru-RU&include_adult=false&page={pg}")));
            foreach (var d in pages)
                foreach (var r in ((JArray)d?["results"] ?? new JArray()).Children<JObject>())
                {
                    string t = (string)r["media_type"];
                    if (t == "person")
                    {
                        if (!string.IsNullOrEmpty(type)) continue;               // при выборе «фильмы/сериалы/аниме» людей не показываем
                        if (string.IsNullOrEmpty((string)r["profile_path"])) continue;
                        var kf = ((JArray)r["known_for"] ?? new JArray()).Children<JObject>().Select(x => (string)x["title"] ?? (string)x["name"]).Where(x => !string.IsNullOrEmpty(x)).Take(3);
                        all.Add(new JObject { ["media_type"] = "person", ["id"] = r["id"], ["name"] = r["name"], ["profile_path"] = r["profile_path"], ["department"] = r["known_for_department"], ["known_for"] = string.Join(", ", kf), ["popularity"] = r["popularity"] });
                        continue;
                    }
                    if (t != "movie" && t != "tv") continue;
                    if (string.IsNullOrEmpty((string)r["poster_path"])) continue;
                    if (filtered && !PassFilter(r, type, from, to, country, minr)) continue;
                    all.Add(r);
                }
        }
        catch (Exception ex) { return Json(new { results = all, error = ex.GetType().Name + ": " + ex.Message }); }
        await Availability.Filter(all, "movie", null, KpStore.ResolveProfile(Request.Headers["X-KP-Profile"].FirstOrDefault() ?? Request.Query["profile"].FirstOrDefault()), 800, strict: false);
        return Json(new { results = all });
    }

    // Поиск по одной категории (фильмы, мультфильмы, люди, сериалы, мультсериалы, аниме, аниме-сериалы): search/movie|tv|person TMDB;
    // страницы просматриваются, пока не наберётся 24 подходящих результата (максимум 3 страницы за запрос), next_page — продолжение
    static bool CatAccept(JObject item, string category)
    {
        string media = (string)item["media_type"];
        if (category == "person") return media == "person";
        bool animation = ((JArray)item["genre_ids"] ?? new JArray()).Any(g => g.Type == JTokenType.Integer && (int)g == 16);
        bool anime = CardKind.IsAnime(item);
        return category switch
        {
            "movie" => media == "movie" && !animation,
            "cartoon_movie" => media == "movie" && animation && !anime,
            "tv" => media == "tv" && !animation,
            "cartoon_tv" => media == "tv" && animation && !anime,
            "anime_movie" => media == "movie" && anime,
            "anime_tv" => media == "tv" && anime,
            _ => false
        };
    }

    [HttpGet, AllowAnonymous]
    [Route("home/search/v2")]
    public async Task<ActionResult> SearchV2(string q = null, string category = "movie", int page = 1, int from = 0, int to = 0, string country = "all", double minr = 0)
    {
        string media = category switch
        {
            "movie" or "cartoon_movie" or "anime_movie" => "movie",
            "tv" or "cartoon_tv" or "anime_tv" => "tv",
            "person" => "person",
            _ => null
        };
        if (media == null || page < 1 || page > 500) return Json(new { error = "bad_category_or_page" }, 400);
        q = (q ?? "").Trim();
        if (q.Length < 2 || q.Length > 100) return Json(new { results = new JArray(), next_page = (int?)null });
        var results = new JArray();
        var seen = new HashSet<string>();
        var profile = KpStore.ResolveProfile(Request.Headers["X-KP-Profile"].FirstOrDefault() ?? Request.Query["profile"].FirstOrDefault());
        int cursor = page, maxPage = 500, scanned = 0;
        bool wantLift = page == 1 && (category == "movie" || category == "tv") && ProfileLibrary.LiftOnlyAllowed()
            && HomeDb.Get("module_lift") == "1" && ProfilePolicy.SourceEnabled("lift") && LiftRuntime.IsConfigured
            && minr <= 0 && (string.IsNullOrEmpty(country) || country == "all" || country == "any");
        Task<JObject> liftTask = wantLift ? Task.Run(async () =>
        {
            try
            {
                using var lcts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
                lcts.CancelAfter(3500);
                return await LiftRuntime.Client.Search(q, lcts.Token);
            }
            catch { return null; }
        }) : Task.FromResult<JObject>(null);
        try
        {
            while (scanned < 3 && cursor <= maxPage && results.Count < 24)
            {
                var data = await KpMap.TmdbRaw($"search/{media}?query={Uri.EscapeDataString(q)}&language=ru-RU&include_adult=false&page={cursor}");
                if (data == null || data["results"] is not JArray items || (bool?)data["success"] == false)
                    return Json(new { error = "metadata_unavailable" }, 502);
                maxPage = Math.Min(500, (int?)data["total_pages"] ?? cursor);
                foreach (var original in items.OfType<JObject>())
                {
                    var item = (JObject)original.DeepClone();
                    item["media_type"] = media;                                        // search/movie|tv|person его не добавляет
                    if (!CatAccept(item, category)) continue;
                    if (media == "person")
                    {
                        if (string.IsNullOrEmpty((string)item["profile_path"])) continue;
                        item["department"] = item["known_for_department"];
                        item["known_for"] = string.Join(", ", ((JArray)item["known_for"] ?? new JArray()).OfType<JObject>().Take(3).Select(x => (string)x["title"] ?? (string)x["name"]));
                    }
                    else
                    {
                        if (string.IsNullOrEmpty((string)item["poster_path"])) continue;
                        if (!PassFilter(item, "", from, to, country, minr)) continue;
                    }
                    if (!seen.Add(media + ":" + (string)item["id"])) continue;
                    results.Add(item);
                }
                cursor++; scanned++;
            }
            if (media != "person") await Availability.Filter(results, media, null, profile, 800, strict: false);
            if (wantLift)
            {
                try
                {
                    var rawLift = await liftTask;
                    if (rawLift?["items"] is JArray liftItems && liftItems.Count > 0)
                    {
                        var matchedIds = LiftBindings.GetMatchedItemIds();
                        var tmdbInfos = results.OfType<JObject>().Select(c =>
                        {
                            string ru = ((string)(media == "tv" ? c["name"] : c["title"]) ?? "").Trim();
                            string orig = ((string)(media == "tv" ? c["original_name"] : c["original_title"]) ?? "").Trim();
                            string d = (string)(media == "tv" ? c["first_air_date"] : c["release_date"]) ?? "";
                            int yr = d.Length >= 4 && int.TryParse(d.Substring(0, 4), out int py) ? py : 0;
                            return (ru, orig, yr);
                        }).ToList();
                        var freshLift = new List<JObject>();
                        int added = 0;
                        foreach (var rawItem in liftItems.OfType<JObject>())
                        {
                            if (added >= 5) break;
                            long lid = (long?)rawItem["id"] ?? 0;
                            if (lid <= 0 || matchedIds.Contains(lid) || !seen.Add("lf:" + lid)) continue;
                            string lname = ((string)rawItem["name"] ?? "").Trim();
                            int lyr = (int?)rawItem["year"] ?? 0;
                            if ((from > 0 || to > 0) && (lyr <= 0 || (from > 0 && lyr < from) || (to > 0 && lyr > to))) continue;
                            if (string.IsNullOrEmpty(lname) || LiftMatcher.ScoreCandidate(new[] { lname }, lyr, media, rawItem) < 0) continue;
                            if (tmdbInfos.Any(t => LiftMatcher.ScoreCandidate(new[] { t.ru, t.orig }, t.yr, media, rawItem) >= 60)) continue;
                            var card = LiftMatcher.LiftOnlyCard(rawItem, media);
                            if (card == null || !Availability.HasRu(card)) continue;
                            if (lyr >= DateTime.UtcNow.Year - 1) freshLift.Add(card);
                            results.Add(card);
                            added++;
                        }
                        if (freshLift.Count > 0) LiftOnlyStore.PutRange(freshLift);
                    }
                }
                catch { }
            }
            return Json(new { results, next_page = cursor <= maxPage ? (int?)cursor : null, scanned_pages = scanned });
        }
        catch { return Json(new { error = "metadata_unavailable" }, 502); }
    }

    // страница человека: фильмография (актёр/режиссёр/сценарист) по популярности
    [HttpGet, AllowAnonymous]
    [Route("home/person")]
    public async Task<ActionResult> Person(long id = 0)
    {
        if (id <= 0) return Json(new { error = "bad_id" }, 400);
        try
        {
            var infoT = KpMap.TmdbRaw($"person/{id}?language=ru-RU");
            var credT = KpMap.TmdbRaw($"person/{id}/combined_credits?language=ru-RU");
            var info = await infoT; var cr = await credT;
            var seen = new HashSet<string>();
            var items = new List<JObject>();
            void Add(JArray arr, string role)
            {
                foreach (var r in (arr ?? new JArray()).Children<JObject>())
                {
                    string t = (string)r["media_type"];
                    if (t != "movie" && t != "tv") continue;
                    if (string.IsNullOrEmpty((string)r["poster_path"])) continue;
                    var g = ((JArray)r["genre_ids"] ?? new JArray()).Select(x => (int)x).ToList();
                    if (g.Contains(10767) || g.Contains(10763) || g.Contains(10764)) continue;      // ток-шоу, новости, реалити с «Self»
                    if (role == "cast" && ((string)r["character"] ?? "").Contains("Self")) continue;
                    if (!seen.Add(t + (long)r["id"])) continue;
                    r["role"] = role == "cast" ? "актёр" : (string)r["job"] ?? "съёмочная группа";
                    items.Add(r);
                }
            }
            // у режиссёра сперва режиссура, у актёра сперва роли
            bool dir = (string)info["known_for_department"] == "Directing" || (string)info["known_for_department"] == "Writing";
            if (dir) { Add(((JArray)cr["crew"])?.Children<JObject>().Where(x => (string)x["job"] == "Director" || (string)x["job"] == "Writer" || (string)x["job"] == "Screenplay").Aggregate(new JArray(), (a, x) => { a.Add(x); return a; }), "crew"); Add((JArray)cr["cast"], "cast"); }
            else { Add((JArray)cr["cast"], "cast"); Add(((JArray)cr["crew"])?.Children<JObject>().Where(x => (string)x["job"] == "Director").Aggregate(new JArray(), (a, x) => { a.Add(x); return a; }), "crew"); }
            var sorted = items.OrderByDescending(x => (double?)x["vote_count"] ?? 0).Take(60).ToList();
            return Json(new
            {
                person = new { id, name = (string)info["name"], biography = (string)info["biography"] ?? "", profile_path = (string)info["profile_path"], department = (string)info["known_for_department"], birthday = (string)info["birthday"], place = (string)info["place_of_birth"] },
                results = sorted
            });
        }
        catch (Exception ex) { return Json(new { error = ex.GetType().Name + ": " + ex.Message, results = new JArray() }, 502); }
    }

    // Адрес TorrServer для всех устройств: задаётся в веб-панели, Lampa подхватывает его при запуске
    [HttpGet, AllowAnonymous]
    [Route("home/torrserver")]
    public async Task<ActionResult> TorrServerCfg(string url = null, bool test = false)
    {
        if (url != null)
        {
            if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
            url = url.Trim().TrimEnd('/');
            if (url.Length > 0 && !Regex.IsMatch(url, @"^https?://[\w.\-]+(:\d{1,5})?(/[\w./\-]*)?$")) return Json(new { error = "bad_url" }, 400);
            HomeDb.Set("torrserver_url", url);
        }
        string cur = HomeDb.Get("torrserver_url");
        if (string.IsNullOrEmpty(cur) && url == null) { cur = Environment.GetEnvironmentVariable("HOME_TORRSERVER") ?? ""; if (cur.Length > 0) HomeDb.Set("torrserver_url", cur); }   // по умолчанию — из переменной окружения
        if (!test) return Json(new { url = cur });
        try
        {
            using var c = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string v = await c.GetStringAsync(cur + "/echo");
            int? torrentsCount = null, activeTorrents = null;
            try
            {
                using var tsCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(3));
                using var content = new System.Net.Http.StringContent("{\"action\":\"list\"}", System.Text.Encoding.UTF8, "application/json");
                using var tr = await c.PostAsync(cur + "/torrents", content, tsCts.Token);
                if ((int)tr.StatusCode == 200)
                {
                    string raw = await tr.Content.ReadAsStringAsync(tsCts.Token);
                    if (JToken.Parse(raw) is JArray arr)
                    {
                        torrentsCount = arr.Count;
                        activeTorrents = arr.Children<JObject>().Count(t => (int?)t["stat"] is 2 or 3);
                    }
                }
            }
            catch { }
            return Json(new { url = cur, ok = true, version = v, torrents_count = torrentsCount, active_torrents = activeTorrents });
        }
        catch (Exception ex) { return Json(new { url = cur, ok = false, error = ex.GetType().Name }); }
    }

    [HttpGet, AllowAnonymous, Route("home/channel-speed")]
    public ActionResult ChannelSpeedGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        return Json(new { speed_mbps = ChannelSpeedMbps() });
    }

    public static int ChannelSpeedMbps()
    {
        string raw = HomeDb.Get("channel_speed_mbps");
        return int.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v) && v >= 0 && v <= 10000 ? v : 0;
    }

    [HttpPost, AllowAnonymous, Route("home/channel-speed")]
    public async Task<ActionResult> ChannelSpeedSet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        var user = Profiles.Current ?? Profiles.FromRequest(HttpContext);
        if (Profiles.Enabled && (user == null || user.Child))
            return Json(new { error = user == null ? "session_required" : "profile_forbidden" }, user == null ? 401 : 403);
        string raw;
        using (var sr = new System.IO.StreamReader(Request.Body, System.Text.Encoding.UTF8, leaveOpen: true))
            raw = await sr.ReadToEndAsync();
        JObject body = null;
        try { if (!string.IsNullOrWhiteSpace(raw)) body = JObject.Parse(raw); } catch { }
        var tok = body?["speed_mbps"];
        int speed = -1;
        bool parsed = false;
        if (tok != null)
        {
            if (tok.Type == JTokenType.Integer)
            {
                try { long lv = (long)tok; if (lv >= 0 && lv <= 10000) { speed = (int)lv; parsed = true; } } catch { }
            }
            else if (tok.Type == JTokenType.String)
                parsed = int.TryParse(((string)tok)?.Trim(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out speed);
        }
        if (!parsed || speed < 0 || speed > 10000) return Json(new { error = "bad_speed" }, 400);
        HomeDb.Set("channel_speed_mbps", speed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Json(new { ok = true, speed_mbps = speed });
    }

    [HttpGet, AllowAnonymous, Route("home/kp/sub")]
    public ActionResult KpSub()
    {
        Response.Headers["Cache-Control"] = "no-store";
        var owner = Profiles.Current;
        if (!KpBrowser.ManagedCapture || owner == null || owner.Child || !DeviceStore.ValidId(owner.Device))
            return Json(new { has = false });
        var binding = KpBrowser.CaptureBinding(owner.Device);
        if (binding == null) return Json(new { has = false, state = "unassigned" });
        string state = KpBrowser.CaptureState(binding);
        int? days = state == "active" ? binding.SubscriptionDays : null;
        long freshForMs = state == "active" ? Math.Max(0, binding.Observed + KpBrowser.CaptureFreshMs - HomeDb.Now()) : 0;
        return Json(new { has = days.HasValue, state, days, expired = days == 0, fresh_for_ms = freshForMs });
    }
    // состав главного экрана оболочки: ряды (порядок и адреса данных), переключаемые ряды по настройкам устройства
    [HttpGet, AllowAnonymous]
    [Route("home/collections")]
    public async Task<ActionResult> Collections()
    {
        if (Profiles.Enabled && Profiles.Current?.Child == true)
            return Json(new { results = new JArray() });
        var list = await CubCollections.GetListAsync();
        if (list == null)
        {
            Response.Headers["Cache-Control"] = "no-store";
            return new ContentResult { Content = "{\"results\":[],\"error\":\"collections_unavailable\"}", ContentType = "application/json; charset=utf-8", StatusCode = 503 };
        }
        return Json(new { results = list });
    }

    [HttpGet, AllowAnonymous, Route("home/admin/cub")]
    public ActionResult AdminCubGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        return Json(CubCollections.Status());
    }

    [HttpPost, AllowAnonymous, Route("home/admin/cub/test")]
    public async Task<ActionResult> AdminCubTest()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        var (busy, result) = await CubCollections.TestAsync(HttpContext.RequestAborted);
        if (busy) return Json(new { error = "probe_busy" }, 429);
        return Json(result);
    }

    [HttpPost, AllowAnonymous, Route("home/admin/cub/clear")]
    public ActionResult AdminCubClear()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        CubCollections.Clear();
        return Json(CubCollections.Status());
    }

    [HttpGet, AllowAnonymous, Route("home/admin/availability")]
    public ActionResult AdminAvailabilityGet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        var st = JObject.FromObject(Availability.Stats());
        st["min_quality_height"] = TorrentQuality.MinQualityHeight();
        return Json(st);
    }

    [HttpPost, AllowAnonymous, Route("home/admin/availability")]
    public async Task<ActionResult> AdminAvailabilitySet()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        JObject b;
        try { using var sr = new StreamReader(Request.Body); b = JObject.Parse(await sr.ReadToEndAsync()); }
        catch { return Json(new { error = "bad_json" }, 400); }
        bool changed = false;
        if (b["strict"] != null)
        {
            if (b["strict"].Type != JTokenType.Boolean) return Json(new { error = "bad_strict" }, 400);
            HomeDb.Set("availability_strict", (bool)b["strict"] ? "1" : "0");
            changed = true;
        }
        if (b["min_quality_height"] != null)
        {
            if (!int.TryParse(b["min_quality_height"].ToString(), out int mq) || (mq != 0 && mq != 720 && mq != 1080))
                return Json(new { error = "bad_min_quality_height" }, 400);
            HomeDb.Set("min_quality_height", mq.ToString());
            changed = true;
        }
        if (!changed) return Json(new { error = "empty_update" }, 400);
        KinoPubCardsController.InvalidateStripsDebounced();
        var st = JObject.FromObject(Availability.Stats());
        st["min_quality_height"] = TorrentQuality.MinQualityHeight();
        return Json(st);
    }

    [HttpPost, AllowAnonymous, Route("home/admin/availability/clear")]
    public ActionResult AdminAvailabilityClear()
    {
        Response.Headers["Cache-Control"] = "no-store";
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        Availability.Clear();
        return Json(Availability.Stats());
    }

    // состав главного экрана оболочки: ряды (порядок и адреса данных), переключаемые ряды по настройкам устройства
    [HttpGet, AllowAnonymous]
    [Route("home/shell/config")]
    public ActionResult ShellConfig(string dev = null, string profile = null, string caps = null)
    {
        bool hasCollectionsCap = (caps ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Contains("collections", StringComparer.OrdinalIgnoreCase);
        string prof = string.IsNullOrEmpty(profile) ? "main" : profile;
        JObject cfg = new JObject();
        if (DeviceStore.ValidId(dev)) { try { cfg = DeviceStore.Hello(dev, null, null) ?? new JObject(); } catch { } }
        // профиль каналов YouTube не выбран на устройстве: берём тот, где больше всего подписок (а не пустой «main»)
        if (string.IsNullOrEmpty((string)cfg["ytprof"]))
        {
            try
            {
                var best = YtStore.Profiles().Children<JObject>().OrderByDescending(x => (long)x["subs"]).FirstOrDefault();
                cfg["ytprof"] = best != null && (long)best["subs"] > 0 ? (string)best["name"] : "main";
            }
            catch { cfg["ytprof"] = "main"; }
        }
        bool On(string k, bool def) { var v = (string)cfg[k]; return string.IsNullOrEmpty(v) ? def : v != "0"; }
        string P(string mode) => $"/kp/cards?mode={mode}&page=1&strip=24&profile={Uri.EscapeDataString(prof)}";
        var rows = new JArray
        {
            Row("continue", "Продолжить просмотр", P("continue"), "wide"),
            Row("history", "История", P("history"), "wide"),
            Row("watching", "Мои сериалы", P("watching"), "poster"),
            Row("watching_cartoons", "Мои мультсериалы", P("watching_cartoons"), "poster"),
            Row("my_cartoons", "Мои мультфильмы", P("my_cartoons"), "poster"),
            Row("new_movie", "Новые фильмы", P("new_movie"), "poster"),
            Row("new_serial", "Новые сериалы", P("new_serial"), "poster"),
            // «Лучшие новинки»: рейтинг и окно времени задаются настройками устройства (mc_toprate, mc_topnew); выключается mc_top=0
            Row("top_new", "Лучшие новинки", P("top_new") + (DeviceStore.ValidId(dev) ? "&dev=" + Uri.EscapeDataString(dev) : ""), "poster"),
            Row("watching_anime", "Мои аниме", P("watching_anime"), "poster"),
            Row("anime", "Аниме", P("anime"), "poster"),
            Row("ru_serial", "Отечественные сериалы", P("ru_serial"), "poster"),
            Row("ru_movie", "Отечественные фильмы", P("ru_movie"), "poster"),
            Row("new_cartoon", "Мультфильмы", P("new_cartoon"), "poster"),
            Row("new_cartoon_series", "Мультсериалы", P("new_cartoon_series"), "poster")
        };
        if (!On("mc_top", true)) { foreach (var tr in rows.Children<JObject>().Where(x => (string)x["id"] == "top_new").ToList()) tr.Remove(); }
        if (hasCollectionsCap && !(Profiles.Enabled && Profiles.Current?.Child == true))
        {
            int insertAt = -1;
            for (int i = 0; i < rows.Count; i++)
                if ((string)rows[i]["id"] == "top_new") { insertAt = i + 1; break; }
            var colRow = Row("collections", "Подборки", "/home/collections", "wide");
            if (insertAt >= 0 && insertAt <= rows.Count) rows.Insert(insertAt, colRow);
            else rows.Add(colRow);
        }
        string ytPack = string.IsNullOrEmpty((string)cfg["ytprof"]) ? "main" : (string)cfg["ytprof"];
        if (Profiles.Enabled && Profiles.Current != null) { YtStore.AdoptDeviceChoice(ytPack); ytPack = YtStore.ResolvePack(null); }
        if (On("mc_yt", true) && ProfilePolicy.SourceEnabled("youtube")) rows.Add(Row("youtube", "YouTube · подписки", $"/yt/feed?n=30&profile={Uri.EscapeDataString(ytPack)}", "wide"));
        if (On("mc_vk", true) && ProfilePolicy.SourceEnabled("vk")) rows.Add(Row("vk", "VK · плейлисты", "/vk/feed?n=30", "wide"));
        rows.Add(Row("my_movies", "Мои фильмы", P("my_movies"), "poster"));
        var allRows=(JArray)rows.DeepClone();
        if(Profiles.Enabled){
            var prefs=HomeDb.With(c=>Profiles.Rows(c,"SELECT row_id,enabled,sort_order FROM profile_rows WHERE profile_id=@p",("@p",Profiles.CurrentId))).ToDictionary(x=>(string)x[0]);
            rows=new JArray(rows.Children<JObject>().Where(r=>!prefs.TryGetValue((string)r["id"],out var x)||Convert.ToInt64(x[1])!=0).OrderBy(r=>prefs.TryGetValue((string)r["id"],out var x)?Convert.ToInt32(x[2]):1000+allRows.IndexOf(allRows.First(a=>(string)a["id"]==(string)r["id"]))));
        }
        return Json(new
        {
            rows, all_rows=allRows,
            sources = new { youtube = ProfilePolicy.SourceEnabled("youtube"), vk = ProfilePolicy.SourceEnabled("vk") },
            profile = prof,
            toggles = new { youtube = On("mc_yt", true) && ProfilePolicy.SourceEnabled("youtube"), wrestling = On("mc_wr", true), music = On("mc_ym", false), sources = On("mc_src", true) },
            dev = cfg,
            channel_speed_mbps = ChannelSpeedMbps(),
            server = new { id = ServerId(), time = DateTime.UtcNow, lists = KpBridge.ListsAt() }
        });
    }

    static JObject Row(string id, string title, string url, string style) => new JObject { ["id"] = id, ["title"] = title, ["url"] = url, ["style"] = style };

    // ----- устройства -----
    [HttpGet, AllowAnonymous]
    [Route("home/kp/lists")]
    public ActionResult KpLists() => Json(new { at = KpBridge.ListsAt() });

    [HttpGet, AllowAnonymous]
    [Route("home/dev/hello")]
    public ActionResult DevHello(string dev = null, string name = null, string init = null)
    {
        if (!DeviceStore.ValidId(dev)) return Json(new { error = "bad_dev" }, 400);
        if(Profiles.Enabled&&Profiles.Current?.Admin!=true&&Profiles.Current?.Device!=dev)return Json(new{error="device_forbidden"},403);
        return Json(new { cfg = DeviceStore.Hello(dev, name, init) });
    }

    [HttpGet, AllowAnonymous]
    [Route("home/dev/list")]
    public ActionResult DevList() => Json(new { devices = DeviceStore.List(), keys = DeviceStore.Keys });

    [HttpPost, AllowAnonymous]
    [Route("home/dev/rename")]
    public ActionResult DevRename(string dev = null, string name = null)
    {
        if (!Guard.Ok(Request) || (Profiles.Enabled && Profiles.Current?.Admin != true)) return Json(new { error = "admin_required" }, 403);
        if (!DeviceStore.ValidId(dev) || (name == null && !Request.Query.ContainsKey("name"))) return Json(new { error = "bad_name" }, 400);
        // ASP.NET binds an explicitly empty query value to null; it means reset.
        name = (name ?? "").Trim();
        if (name.Length > 80 || name.Any(char.IsControl)) return Json(new { error = "bad_name" }, 400);
        return DeviceStore.Rename(dev, name) ? Json(new { ok = true }) : Json(new { error = "device_not_found" }, 404);
    }

    // ?dev=&k=&v=   (v не задан — настройка снимается и устройство использует свою)
    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/dev/set")]
    public ActionResult DevSet(string dev = null, string k = null, string v = null)
    {
        if(!Guard.Ok(Request))return Json(new{error="forbidden"},403);
        if(Profiles.Enabled&&Profiles.Current?.Admin!=true&&(Profiles.Current?.Device!=dev||k=="viewer"))return Json(new{error="device_forbidden"},403);
        if (!DeviceStore.ValidId(dev) || k == null || !DeviceStore.Keys.Contains(k)) return Json(new { error = "bad" }, 400);
        if (k == "kpprof" && !string.IsNullOrEmpty(v) && !KpStore.CanUse(v, dev)) return Json(new { error = "locked" }, 409);
        if (k == "maxh" && !string.IsNullOrEmpty(v) && int.TryParse(v.Trim(), out int mhVal))
            DeviceStore.SetQualitySync(dev, mhVal);
        else
            DeviceStore.Set(dev, k, v);
        return Json(new { ok = true });
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/dev/forget")]
    public ActionResult DevForget(string dev = null)
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        if (!DeviceStore.ValidId(dev)) return Json(new { error = "bad" }, 400);
        HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM devices WHERE id=@i", ("@i", dev)));
        return Json(new { ok = true });
    }

    // ----- обои: загрузка и удаление -----
    static bool SafeName(string n) => !string.IsNullOrEmpty(n) && n.Length <= 80 && Regex.IsMatch(n, @"^[^/\\:*?""<>|]+\.(jpe?g|png|webp)$", RegexOptions.IgnoreCase) && !n.Contains("..");

    [HttpPost, AllowAnonymous]
    [Route("home/wallpaper/upload")]
    public async Task<ActionResult> WallUpload(string name = null)
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        if (!SafeName(name)) return Json(new { error = "bad_name" }, 400);
        Directory.CreateDirectory(wallDir);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await Request.Body.ReadAsync(buf, 0, buf.Length)) > 0)
        {
            ms.Write(buf, 0, n);
            if (ms.Length > 12 * 1024 * 1024) return Json(new { error = "too_big" }, 413);
        }
        if (ms.Length < 64) return Json(new { error = "empty" }, 400);
        await System.IO.File.WriteAllBytesAsync(Path.Combine(wallDir, name), ms.ToArray());
        return Json(new { ok = true, size = ms.Length });
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/wallpaper/delete")]
    public ActionResult WallDelete(string name = null)
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        if (!SafeName(name)) return Json(new { error = "bad_name" }, 400);
        try { System.IO.File.Delete(Path.Combine(wallDir, name)); } catch { }
        return Json(new { ok = true });
    }

    // ----- служебное -----
    [HttpGet, HttpPost, AllowAnonymous]
    [Route("anime/cache/clear")]
    public ActionResult AnimeClear()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM anime_map"));
        return Json(new { ok = true });
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/hidden/clear")]
    public ActionResult HiddenClear()
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM hidden WHERE profile_id=@profile"));
        return Json(new { ok = true });
    }

    // токен AnimeLib (anilib.me): сохраняем в cache/animelib.json — этот файл читает и модуль Lampac, и наш слой «Аниме»
    static readonly string alTokenPath = Path.Combine(Directory.GetCurrentDirectory(), "cache", "animelib.json");

    [HttpGet, AllowAnonymous]
    [Route("home/animelib/status")]
    public ActionResult AlStatus()
    {
        bool has = false, refresh = false;
        try
        {
            if (System.IO.File.Exists(alTokenPath))
            {
                var j = JObject.Parse(System.IO.File.ReadAllText(alTokenPath));
                has = !string.IsNullOrEmpty((string)j["token"]);
                refresh = !string.IsNullOrEmpty((string)j["refresh_token"]);
            }
        }
        catch { }
        return Json(new { has_token = has, has_refresh = refresh });
    }

    [HttpPost, AllowAnonymous]
    [Route("home/animelib/token")]
    public async Task<ActionResult> AlToken()
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        try
        {
            using var sr = new StreamReader(Request.Body);
            var j = JObject.Parse(await sr.ReadToEndAsync());
            string access = ((string)j["access"] ?? "").Trim(), refresh = ((string)j["refresh"] ?? "").Trim();
            if (access.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) access = access.Substring(7).Trim();
            if (access.Length < 20) return Json(new { error = "token_too_short" }, 400);
            Directory.CreateDirectory(Path.GetDirectoryName(alTokenPath));
            var o = new JObject { ["token"] = access, ["refresh_token"] = refresh, ["refresh_time"] = DateTimeOffset.UtcNow.AddDays(20).ToUnixTimeSeconds() };
            System.IO.File.WriteAllText(alTokenPath, o.ToString(Formatting.None));
            return Json(new { ok = true, has_refresh = refresh.Length > 0 });
        }
        catch (Exception ex) { return Json(new { error = ex.GetType().Name }, 400); }
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/animelib/forget")]
    public ActionResult AlForget()
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        try { System.IO.File.Delete(alTokenPath); } catch { }
        return Json(new { ok = true });
    }

    // ----- профили Кинопаба: добавить (новый аккаунт/устройство) и удалить -----
    // Профиль — отдельное «устройство» в аккаунте kino.pub со своим набором качества; привязывается кодом к любому аккаунту.
    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/kp/profile/add")]
    public ActionResult KpProfileAdd(string label = null, string kind = "fhd")
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        label = (label ?? "").Trim();
        if (label.Length < 2 || label.Length > 40) return Json(new { error = "bad_label" }, 400);
        var preset = kind switch
        {
            "uhd" => new JObject { ["supportHevc"] = 1, ["supportHdr"] = 1, ["support4k"] = 1 },
            "uhd_sdr" => new JObject { ["supportHevc"] = 1, ["supportHdr"] = 0, ["support4k"] = 1 },
            "avc" => new JObject { ["supportHevc"] = 0, ["supportHdr"] = 0, ["support4k"] = 0 },
            _ => new JObject { ["supportHevc"] = 1, ["supportHdr"] = 0, ["support4k"] = 0 }
        };
        var o = KpStore.Load();
        var profiles = (JObject)(o["profiles"] ??= new JObject());
        string id;
        do { id = "p" + Guid.NewGuid().ToString("N").Substring(0, 6); } while (profiles[id] != null);
        var created = new JObject { ["label"] = label, ["preset"] = preset };
        profiles[id] = created;
        KpStore.Write(o);
        return Json(new { ok = true, id, label });
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/kp/profile/model")]
    public ActionResult KpProfileModel(string profile = null, string model = null)
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        if (KpStore.Profile(KpStore.Load(), profile) == null) return Json(new { error = "unknown" }, 404);
        return Json(new { error = "device_locked" }, 409);
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("home/kp/profile/delete")]
    public async Task<ActionResult> KpProfileDelete(string profile = null)
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        if (string.IsNullOrEmpty(profile) || profile == KpStore.DefaultProfile || profile == "uhd") return Json(new { error = "protected" }, 400);
        var o = KpStore.Load();
        if (KpStore.Profile(o, profile) == null) return Json(new { error = "unknown" }, 404);
        // освобождаем слот устройства в аккаунте kino.pub (если профиль был привязан), затем убираем профиль
        try
        {
            using var h = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            h.DefaultRequestHeaders.Add("X-KP-Profile", profile);
            await h.GetAsync("http://127.0.0.1:9118/kp/auth/reset?profile=" + Uri.EscapeDataString(profile));
        }
        catch { }
        o = KpStore.Load();
        ((JObject)o["profiles"]).Remove(profile);
        KpStore.Write(o);
        return Json(new { ok = true });
    }
}
