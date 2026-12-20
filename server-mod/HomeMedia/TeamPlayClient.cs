using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class TeamPlayClient
{
    public const string BaseUrl = "https://teamplay.city/beta";
    static readonly SemaphoreSlim refreshLock = new(1, 1);
    static string cachedVersion = "2026.12.19.21.56.44";
    static string cachedProxy = null;
    static HttpClient _http;
    static readonly object httpLock = new();

    static HttpClient Http()
    {
        string proxy = NetworkProxy.Route("teamplay", "");
        lock (httpLock)
        {
            if (_http != null && cachedProxy == proxy) return _http;
            var handler = new SocketsHttpHandler
            {
                Proxy = NetworkProxy.Web(proxy),
                UseProxy = !string.IsNullOrWhiteSpace(proxy),
                AllowAutoRedirect = true,
                ConnectTimeout = TimeSpan.FromSeconds(8)
            };
            _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
            cachedProxy = proxy;
            return _http;
        }
    }

    static string ClientHeader => $"teamplay-web/{cachedVersion}/Browser Desktop Windows Chromium 158";
    const string BrowserUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/158.0.0.0 Safari/537.36";

    public static async Task<string> FetchRuntimeVersionAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/config/runtime.json");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            using var resp = await Http().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return cachedVersion;
            var j = JObject.Parse(await resp.Content.ReadAsStringAsync(ct));
            string ver = (string)j["playerVersion"] ?? (string)j["buildVersion"];
            if (!string.IsNullOrWhiteSpace(ver)) cachedVersion = ver.Trim();
        }
        catch { }
        return cachedVersion;
    }

    public static async Task<(bool ok, TpAuthSession session, string error)> ExchangeCodeAsync(string code, string deviceName = "TeamPlay Web", CancellationToken ct = default)
    {
        if (!Regex.IsMatch(code ?? "", @"^\d{6}$")) return (false, null, "bad_code");
        await FetchRuntimeVersionAsync(ct);
        try
        {
            var body = new JObject { ["code"] = code, ["deviceName"] = deviceName }.ToString();
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v3/player/auth/exchange");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("X-TeamPlay-Client", ClientHeader);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await Http().SendAsync(req, ct);
            string raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode) return (false, null, $"http_{(int)resp.StatusCode}");
            var j = JObject.Parse(raw);
            var d = j["data"] as JObject ?? j;
            string access = (string)d["accessToken"];
            string refresh = (string)d["refreshToken"];
            if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) return (false, null, "missing_tokens");
            long now = HomeDb.Now();
            long expIn = (long?)d["accessExpiresIn"] ?? 3600;
            long refExpIn = (long?)d["refreshExpiresIn"] ?? 30L * 86400;
            var session = new TpAuthSession(
                access, refresh,
                d["userId"]?.ToString() ?? "",
                (string)d["userLogin"] ?? "",
                (string)d["sessionId"] ?? "",
                now + expIn * 1000L,
                now + refExpIn * 1000L);
            TeamPlayStore.SaveAuth(session);
            return (true, session, null);
        }
        catch (Exception ex) { return (false, null, ex.GetType().Name); }
    }

    public static async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        var before = TeamPlayStore.LoadAuth();
        string prevAccess = before?.AccessToken;
        string prevRefresh = before?.RefreshToken;
        await refreshLock.WaitAsync(ct);
        try
        {
            var cur = TeamPlayStore.LoadAuth();
            if (cur == null || string.IsNullOrEmpty(cur.RefreshToken)) return false;
            if (cur.AccessToken != prevAccess || cur.RefreshToken != prevRefresh) return true;
            var body = new JObject { ["refreshToken"] = cur.RefreshToken }.ToString();
            using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v3/player/auth/refresh");
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("X-TeamPlay-Client", ClientHeader);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
            using var resp = await Http().SendAsync(req, ct);
            string raw = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                TeamPlayStore.SetAuthError($"refresh_http_{(int)resp.StatusCode}");
                return false;
            }
            var j = JObject.Parse(raw);
            var d = j["data"] as JObject ?? j;
            string access = (string)d["accessToken"];
            string refresh = (string)d["refreshToken"] ?? cur.RefreshToken;
            if (string.IsNullOrEmpty(access)) return false;
            long now = HomeDb.Now();
            long expIn = (long?)d["accessExpiresIn"] ?? 3600;
            long refExpIn = (long?)d["refreshExpiresIn"] ?? 30L * 86400;
            var next = cur with { AccessToken = access, RefreshToken = refresh, AccessExpiresAt = now + expIn * 1000L, RefreshExpiresAt = now + refExpIn * 1000L };
            TeamPlayStore.SaveAuth(next);
            return true;
        }
        catch (Exception ex) { TeamPlayStore.SetAuthError(ex.GetType().Name); return false; }
        finally { refreshLock.Release(); }
    }

    public static async Task LogoutAsync(CancellationToken ct = default)
    {
        var cur = TeamPlayStore.LoadAuth();
        if (cur != null && !string.IsNullOrEmpty(cur.RefreshToken))
        {
            try
            {
                var body = new JObject { ["refreshToken"] = cur.RefreshToken }.ToString();
                using var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + "/v3/player/auth/logout");
                req.Headers.TryAddWithoutValidation("Accept", "application/json");
                req.Headers.TryAddWithoutValidation("X-TeamPlay-Client", ClientHeader);
                req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                await Http().SendAsync(req, ct);
            }
            catch { }
        }
        TeamPlayStore.ClearAuth();
        TeamPlaySlots.ReleaseAll();
    }

    static async Task<string> GetTokenAsync(CancellationToken ct)
    {
        var cur = TeamPlayStore.LoadAuth();
        if (cur == null) return null;
        if (cur.AccessExpiresAt - HomeDb.Now() < 5 * 60_000L)
        {
            if (await RefreshAsync(ct))
                cur = TeamPlayStore.LoadAuth();
        }
        return cur?.AccessToken;
    }

    static async Task<(int status, string body)> AuthedGetAsync(string pathAndQuery, CancellationToken ct)
    {
        string tok = await GetTokenAsync(ct);
        if (string.IsNullOrEmpty(tok)) return (401, null);
        string url = pathAndQuery.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? pathAndQuery : BaseUrl + pathAndQuery;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + tok);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("X-TeamPlay-Client", ClientHeader);
            req.Headers.TryAddWithoutValidation("User-Agent", BrowserUserAgent);
            using var resp = await Http().SendAsync(req, ct);
            int code = (int)resp.StatusCode;
            string body = await resp.Content.ReadAsStringAsync(ct);
            if (code == 401 && attempt == 0 && await RefreshAsync(ct))
            {
                tok = TeamPlayStore.LoadAuth()?.AccessToken;
                continue;
            }
            if (code >= 200 && code < 300) TeamPlayStore.TouchAuthOk();
            else if (code is 401 or 403 or 429) TeamPlayStore.SetAuthError($"http_{code}");
            return (code, body);
        }
        return (401, null);
    }

    static async Task<JObject> FetchStaticJsonAsync(string relOrAbsUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(relOrAbsUrl)) return null;
        string url = relOrAbsUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? relOrAbsUrl
            : relOrAbsUrl.StartsWith("/beta/", StringComparison.Ordinal) ? "https://teamplay.city" + relOrAbsUrl
            : BaseUrl + "/" + relOrAbsUrl.TrimStart('/');
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.TryAddWithoutValidation("Accept", "application/json");
        using var resp = await Http().SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        string body = await resp.Content.ReadAsStringAsync(ct);
        return JObject.Parse(body);
    }

    public static async Task<(string movieUrl, string seriesUrl)> FetchCatalogUrlsAsync(CancellationToken ct = default)
    {
        var (status, body) = await AuthedGetAsync("/api/options?documents=1&locale=ru-RU&profile=1", ct);
        if (status != 200 || string.IsNullOrEmpty(body)) return (null, null);
        var j = JObject.Parse(body);
        var cu = j["catalog_urls"] as JObject ?? j["data"]?["catalog_urls"] as JObject;
        return ((string)cu?["movie"], (string)cu?["series"]);
    }

    public static Task<JObject> FetchCatalogDocumentAsync(string url, CancellationToken ct = default)
        => FetchStaticJsonAsync(url, ct);

    public static async Task<JObject> FetchCatalogPageAsync(string kind, int cursor, int limit = 150, CancellationToken ct = default)
    {
        string k = kind == "series" ? "series" : "movie";
        var (status, body) = await AuthedGetAsync($"/api/catalog?kind={k}&locale=ru-RU&cursor={cursor}&limit={limit}", ct);
        if (status == 404) return null;
        if (status != 200 || string.IsNullOrEmpty(body))
            throw new HttpRequestException($"tp_catalog_http_{status}");
        return JObject.Parse(body);
    }

    public static async Task<JObject> FetchMovieDetailsAsync(string slug, CancellationToken ct = default)
    {
        var (status, body) = await AuthedGetAsync($"/api/movies/ru-RU/{Uri.EscapeDataString(slug)}?variants=all&document=1", ct);
        if (status == 404) return null;
        if (status != 200 || string.IsNullOrEmpty(body))
            throw new HttpRequestException($"tp_movie_http_{status}");
        var j = JObject.Parse(body);
        string detailsUrl = (string)j["details_url"] ?? (string)j["page_url"] ?? (string)j["data"]?["details_url"];
        return !string.IsNullOrEmpty(detailsUrl) ? await FetchStaticJsonAsync(detailsUrl, ct) : j;
    }

    public static async Task<JObject> FetchSeriesDetailsAsync(long tmdb, CancellationToken ct = default)
    {
        var (status, body) = await AuthedGetAsync($"/api/series/ru-RU/tmdb-{tmdb}?document=1", ct);
        if (status == 404) return null;
        if (status != 200 || string.IsNullOrEmpty(body))
            throw new HttpRequestException($"tp_series_http_{status}");
        var j = JObject.Parse(body);
        string detailsUrl = (string)j["details_url"] ?? (string)j["page_url"] ?? (string)j["data"]?["details_url"];
        return !string.IsNullOrEmpty(detailsUrl) ? await FetchStaticJsonAsync(detailsUrl, ct) : j;
    }

    public static async Task<Dictionary<string, bool>> CheckEntitlementsAsync(IEnumerable<string> assetIds, int slot = 0, CancellationToken ct = default)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        var list = (assetIds ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(200).ToList();
        if (list.Count == 0) return map;
        string ids = string.Join(",", list.Select(Uri.EscapeDataString));
        var (status, body) = await AuthedGetAsync($"/api/entitlements?ids={ids}&slot={slot}", ct);
        if (status != 200 || string.IsNullOrEmpty(body)) return map;
        var arr = JObject.Parse(body)["data"] as JArray;
        if (arr == null) return map;
        foreach (var item in arr.Children<JObject>())
        {
            string aid = (string)item["assetId"];
            if (!string.IsNullOrEmpty(aid)) map[aid] = (bool?)item["playable"] == true;
        }
        return map;
    }

    public static async Task<(bool ok, int status, string streamUrl, string error)> GetStreamUrlAsync(string assetId, int slot = 0, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return (false, 400, null, "bad_asset");
        var (status, body) = await AuthedGetAsync($"/api/stream/{Uri.EscapeDataString(assetId)}?slot={slot}", ct);
        if (status != 200 || string.IsNullOrEmpty(body)) return (false, status, null, $"http_{status}");
        var j = JObject.Parse(body);
        string url = (string)j["data"]?["streamUrl"] ?? (string)j["streamUrl"];
        if (string.IsNullOrEmpty(url)) return (false, 502, null, "empty_stream_url");
        return (true, 200, url, null);
    }

    static readonly Regex rAudioName = new(@"#EXT-X-MEDIA:[^\r\n]*TYPE=AUDIO[^\r\n]*NAME=""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static async Task<List<string>> ProbeHlsVoicesAsync(string streamUrl, CancellationToken ct = default)
    {
        var voices = new List<string>();
        if (string.IsNullOrWhiteSpace(streamUrl)) return voices;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
            using var resp = await Http().SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return voices;
            string m3u8 = await resp.Content.ReadAsStringAsync(ct);
            foreach (Match m in rAudioName.Matches(m3u8))
            {
                string name = m.Groups[1].Value.Trim();
                if (name.Length > 0 && !voices.Contains(name)) voices.Add(name);
            }
        }
        catch { }
        return voices;
    }
}
