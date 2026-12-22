using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

// Lift transport, title/episode bindings, and canonical progress identity.
public sealed record LiftTarget(string Media, long Tmdb, int Season, int Episode, long DirectItem = 0)
{
    public static LiftTarget Parse(string media, long tmdb, int season, int episode, long directItem = 0)
    {
        if (media is not ("movie" or "tv"))
            throw new ArgumentException("lift_bad_target");
        bool hasTmdb = tmdb > 0 && tmdb <= 999999999999L;
        bool hasDirect = directItem > 0 && directItem <= 999999999999L;
        if (hasTmdb == hasDirect || tmdb < 0 || directItem < 0)
            throw new ArgumentException("lift_bad_target");
        if (media == "movie" && (season != 0 || episode != 0))
            throw new ArgumentException("lift_movie_has_no_episode");
        if (media == "tv" && (season < 0 || season > 999 || episode < 1 || episode > 9999))
            throw new ArgumentException("lift_bad_episode");
        return new(media, tmdb, season, episode, directItem);
    }

    public bool IsDirect => DirectItem > 0;
    string IdToken => IsDirect ? "lf" + DirectItem : Tmdb.ToString(CultureInfo.InvariantCulture);
    public string Identity => Media == "movie" ? "movie-" + IdToken : $"tv-{IdToken}-s{Season}e{Episode}";
    public string Card => IdToken + "_" + Media;
    public string Key => $"{Media}:{IdToken}:{Season}:{Episode}";
    public string TitleKey => $"{Media}:{IdToken}";
}

public static class LiftPlaylist
{
    public static JObject Select(JObject playlist, bool movie, int season, int episode)
    {
        if (movie)
        {
            if (playlist?["streams"] is not JObject) throw new InvalidDataException("lift_not_a_movie");
            return (JObject)playlist.DeepClone();
        }
        var candidates = (playlist?["seasons"] as JArray ?? new JArray())
            .Children<JObject>().Where(s => (int?)s["season"] == season)
            .SelectMany(s => (s["episodes"] as JArray ?? new JArray()).Children<JObject>())
            .Where(e => int.TryParse(e["episode"]?.ToString(), out int n) && n == episode).ToArray();
        if (candidates.Length != 1) throw new InvalidDataException("lift_episode_missing_or_ambiguous");
        return (JObject)candidates[0].DeepClone();
    }
}

public static class LiftOnlyStore
{
    const string Key = "lift_only_recent_v1";
    const long TtlMs = 14L * 24 * 3600_000;
    const int MaxItems = 60;
    static readonly object storeLock = new();

    static JObject LoadLocked()
    {
        try
        {
            string raw = HomeDb.Get(Key);
            if (!string.IsNullOrEmpty(raw)) return JObject.Parse(raw);
        }
        catch { }
        return new JObject();
    }

    static void SaveLocked(JObject db)
    {
        try { HomeDb.Set(Key, db.ToString(Newtonsoft.Json.Formatting.None)); } catch { }
    }

    public static void PutRange(IEnumerable<JObject> cards)
    {
        if (cards == null) return;
        long now = HomeDb.Now();
        lock (storeLock)
        {
            var db = LoadLocked();
            foreach (var p in db.Properties().ToList())
                if (p.Value is not JObject o || now - ((long?)o["at"] ?? 0) > TtlMs) db.Remove(p.Name);
            bool changed = false;
            foreach (var c in cards)
            {
                long id = (long?)c?["lift_id"] ?? 0;
                if (id <= 0) continue;
                var clone = (JObject)c.DeepClone();
                clone["at"] = now;
                db[id.ToString(CultureInfo.InvariantCulture)] = clone;
                changed = true;
            }
            if (!changed) return;
            var keep = db.Properties()
                .OrderByDescending(p => (long?)p.Value?["at"] ?? 0)
                .Take(MaxItems)
                .ToList();
            var trimmed = new JObject();
            foreach (var k in keep) trimmed[k.Name] = k.Value;
            SaveLocked(trimmed);
        }
    }

    public static List<JObject> List(string media = null)
    {
        long now = HomeDb.Now();
        int minH = TorrentQuality.MinQualityHeight();
        lock (storeLock)
        {
            var db = LoadLocked();
            var list = new List<JObject>();
            foreach (var p in db.Properties().ToList())
            {
                if (p.Value is not JObject o || now - ((long?)o["at"] ?? 0) > TtlMs) continue;
                if (!string.IsNullOrEmpty(media) && (string)o["media_type"] != media) continue;
                long lid = (long?)o["lift_id"] ?? 0;
                if (minH > 0 && lid > 0)
                {
                    int knownMaxH = (int?)LiftPlaylistCache.Get(lid, allowStale: true)?["max_quality_height"] ?? 0;
                    if (knownMaxH > 0 && knownMaxH < minH) continue;
                }
                var copy = (JObject)o.DeepClone();
                copy.Remove("at");
                list.Add(copy);
            }
            return list;
        }
    }

    public static JObject Get(long itemId)
    {
        if (itemId <= 0) return null;
        long now = HomeDb.Now();
        lock (storeLock)
        {
            var db = LoadLocked();
            if (db[itemId.ToString(CultureInfo.InvariantCulture)] is not JObject o) return null;
            if (now - ((long?)o["at"] ?? 0) > TtlMs) return null;
            var copy = (JObject)o.DeepClone();
            copy.Remove("at");
            return copy;
        }
    }

    public static void Remove(long itemId)
    {
        if (itemId <= 0) return;
        string k = itemId.ToString(CultureInfo.InvariantCulture);
        lock (storeLock)
        {
            var db = LoadLocked();
            if (db.Remove(k)) SaveLocked(db);
        }
    }
}

public static class LiftBindings
{
    const string EpisodeScope = "approved-v1";
    const string TitleScope = "v2";
    static readonly object matchedLock = new();
    static HashSet<long> matchedItems;

    static void EnsureMatchedSet()
    {
        if (matchedItems != null) return;
        var set = new HashSet<long>();
        try
        {
            HomeDb.With(c =>
            {
                foreach (var r in HomeDb.Query(c, "SELECT mapping FROM content_refs WHERE provider='lift' AND ref_kind='title' AND scope=@s", ("@s", TitleScope)))
                {
                    try
                    {
                        var j = JObject.Parse((string)r[0]);
                        if ((string)j["status"] == "matched" && (long?)j["item"] is long id && id > 0)
                            set.Add(id);
                    }
                    catch { }
                }
            });
        }
        catch { }
        matchedItems = set;
    }

    public static HashSet<long> GetMatchedItemIds()
    {
        lock (matchedLock)
        {
            EnsureMatchedSet();
            return new HashSet<long>(matchedItems);
        }
    }

    public static JObject Get(LiftTarget t) => t.IsDirect ? null : HomeDb.With(c =>
    {
        var q = HomeDb.Query(c, "SELECT mapping FROM content_refs WHERE provider='lift' AND ref_kind='episode' AND scope=@s AND external_id=@k",
            ("@s", EpisodeScope), ("@k", t.Key));
        return q.Count == 0 ? null : JObject.Parse((string)q[0][0]);
    });

    public static JObject GetTitle(string media, long tmdb) => HomeDb.With(c =>
    {
        var q = HomeDb.Query(c, "SELECT mapping FROM content_refs WHERE provider='lift' AND ref_kind='title' AND scope=@s AND external_id=@k",
            ("@s", TitleScope), ("@k", $"{media}:{tmdb}"));
        return q.Count == 0 ? null : JObject.Parse((string)q[0][0]);
    });

    /// <summary>Resolves per-episode override first, then title-level matched binding.</summary>
    public static JObject ResolveBinding(LiftTarget t)
    {
        if (t.IsDirect)
        {
            return new JObject
            {
                ["status"] = "matched",
                ["mode"] = "direct",
                ["item"] = t.DirectItem,
                ["movie"] = t.Media == "movie",
                ["provider_season"] = t.Media == "movie" ? 0 : t.Season,
                ["provider_episode"] = t.Media == "movie" ? 0 : t.Episode,
                ["revision"] = "direct",
                ["edition"] = "direct"
            };
        }
        var ep = Get(t);
        if (ep != null) return ep;
        var title = GetTitle(t.Media, t.Tmdb);
        if (title == null || (string)title["status"] != "matched") return null;
        long item = (long?)title["item"] ?? 0;
        if (item <= 0) return null;
        var clone = (JObject)title.DeepClone();
        clone["movie"] = t.Media == "movie";
        clone["provider_season"] = t.Media == "movie" ? 0 : t.Season;
        clone["provider_episode"] = t.Media == "movie" ? 0 : t.Episode;
        return clone;
    }

    public static JObject Put(LiftTarget t, long item, bool movie, int providerSeason, int providerEpisode)
    {
        if (item <= 0 || (t.Media == "movie") != movie || (movie && (providerSeason != 0 || providerEpisode != 0)) || providerSeason < 0 || providerSeason > 999
            || providerEpisode < 0 || providerEpisode > 9999 || (!movie && providerEpisode == 0))
            throw new ArgumentException("lift_bad_binding");
        var mapping = new JObject
        {
            ["item"] = item, ["movie"] = movie, ["provider_season"] = providerSeason, ["provider_episode"] = providerEpisode,
            ["revision"] = Guid.NewGuid().ToString("N"), ["edition"] = Guid.NewGuid().ToString("N"),
            ["approved_by"] = Profiles.CurrentId, ["approved_at"] = HomeDb.Now()
        };
        HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO content_refs(provider,ref_kind,scope,external_id,content_id,mapping)
VALUES('lift','episode',@s,@k,@c,@m) ON CONFLICT(provider,ref_kind,scope,external_id) DO UPDATE SET content_id=@c,mapping=@m",
            ("@s", EpisodeScope), ("@k", t.Key), ("@c", "tmdb:" + t.Media + ":" + t.Tmdb), ("@m", mapping.ToString(Newtonsoft.Json.Formatting.None))));
        return mapping;
    }

    public static JObject PutTitle(string media, long tmdb, JObject mapping)
    {
        if (media is not ("movie" or "tv") || tmdb <= 0 || mapping == null)
            throw new ArgumentException("lift_bad_binding");
        HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO content_refs(provider,ref_kind,scope,external_id,content_id,mapping)
VALUES('lift','title',@s,@k,@c,@m) ON CONFLICT(provider,ref_kind,scope,external_id) DO UPDATE SET content_id=@c,mapping=@m",
            ("@s", TitleScope), ("@k", $"{media}:{tmdb}"), ("@c", $"tmdb:{media}:{tmdb}"), ("@m", mapping.ToString(Newtonsoft.Json.Formatting.None))));
        if ((string)mapping["status"] == "matched" && (long?)mapping["item"] is long id && id > 0)
        {
            lock (matchedLock) { EnsureMatchedSet(); matchedItems.Add(id); }
            LiftOnlyStore.Remove(id);
        }
        return mapping;
    }

    public static bool TryGetTmdbForItem(long itemId, out string media, out long tmdb)
    {
        media = null; tmdb = 0;
        if (itemId <= 0) return false;
        string foundMedia = null;
        long foundTmdb = 0;
        bool ok = HomeDb.With(c =>
        {
            foreach (var r in HomeDb.Query(c,
                "SELECT external_id FROM content_refs WHERE provider='lift' AND ref_kind='title' AND scope=@s AND json_extract(mapping,'$.status')='matched' AND json_extract(mapping,'$.item')=@i LIMIT 1",
                ("@s", TitleScope), ("@i", itemId)))
            {
                var p = ((string)r[0] ?? "").Split(':');
                if (p.Length == 2 && (p[0] is "movie" or "tv") && long.TryParse(p[1], out long tid) && tid > 0)
                {
                    foundMedia = p[0]; foundTmdb = tid;
                    return true;
                }
            }
            return false;
        });
        if (!ok) return false;
        media = foundMedia; tmdb = foundTmdb;
        return true;
    }

    public static Dictionary<string, JObject> GetTitleBatch(IEnumerable<string> keys)
    {
        var result = new Dictionary<string, JObject>(StringComparer.Ordinal);
        var list = (keys ?? Enumerable.Empty<string>()).Where(k => !string.IsNullOrEmpty(k)).Distinct().ToList();
        if (list.Count == 0) return result;
        HomeDb.With(c =>
        {
            for (int offset = 0; offset < list.Count; offset += 400)
            {
                var chunk = list.Skip(offset).Take(400).ToList();
                var pars = new List<(string, object)>(chunk.Count + 1) { ("@s", TitleScope) };
                var ph = new string[chunk.Count];
                for (int i = 0; i < chunk.Count; i++) { ph[i] = "@k" + i; pars.Add((ph[i], chunk[i])); }
                string sql = $"SELECT external_id,mapping FROM content_refs WHERE provider='lift' AND ref_kind='title' AND scope=@s AND external_id IN ({string.Join(",", ph)})";
                foreach (var r in HomeDb.Query(c, sql, pars.ToArray()))
                {
                    try { result[(string)r[0]] = JObject.Parse((string)r[1]); } catch { }
                }
            }
        });
        return result;
    }

    public static string ProgressHash(LiftTarget t) => HomeDb.With(c =>
    {
        var q = HomeDb.Query(c, "SELECT h FROM timeline WHERE profile_id=@profile AND id=@id LIMIT 1", ("@id", t.Identity));
        if (q.Count > 0) return (string)q[0][0];
        // A transport hash only: canonical episode identity remains the existing TMDB identity.
        for (int salt = 0; salt < 10; salt++)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes("lift:" + t.Identity + ":" + salt));
            ulong n = 0; for (int i = 0; i < 8; i++) n = (n << 8) | bytes[i];
            string h = (n % 999999999999999UL + 1).ToString(CultureInfo.InvariantCulture);
            var old = TlV2.Get(c, h);
            if (old == null || old.Id == t.Identity) return h;
        }
        throw new InvalidOperationException("lift_progress_hash_conflict");
    });
}

public sealed class LiftApiClient : IDisposable
{
    readonly HttpClient http;
    readonly Uri[] api;
    readonly HashSet<string> cdn;
    readonly List<string> cdnSuffixes;
    readonly string basic, agent;
    const int MaxJson = 2 * 1024 * 1024;
    static readonly IdnMapping Idn = new();
    static readonly string[] ReservedSuffixes = { ".local", ".internal", ".localhost", ".arpa", ".lan", ".home" };
    static readonly Regex HlsUriAttr = new("URI=\"([^\"]+)\"", RegexOptions.Compiled);

    public LiftApiClient(IEnumerable<Uri> apiRoots, IEnumerable<string> cdnHosts, string basicBase64, string userAgent, HttpMessageHandler handler = null)
    {
        api = (apiRoots ?? Enumerable.Empty<Uri>()).Take(2).ToArray();
        if (api.Length == 0 || api.Any(u => u.Scheme != "https" || u.AbsolutePath != "/" || u.Query != "" || u.UserInfo != ""))
            throw new ArgumentException("lift_bad_api_configuration");
        cdn = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        cdnSuffixes = new List<string>();
        foreach (string raw in cdnHosts ?? Enumerable.Empty<string>())
        {
            string entry = (raw ?? "").Trim();
            if (entry.Length == 0) continue;
            if (entry.StartsWith(".", StringComparison.Ordinal))
            {
                string suf = NormalizeHost(entry[1..]);
                if (suf != null && suf.Contains('.')) cdnSuffixes.Add(suf);
            }
            else
            {
                string host = NormalizeHost(entry, allowIp: true);
                if (host != null) cdn.Add(host);
            }
        }
        if (string.IsNullOrWhiteSpace(userAgent)) throw new ArgumentException("lift_missing_cdn_or_agent");
        try { if (string.IsNullOrEmpty(basicBase64)) throw new FormatException(); Convert.FromBase64String(basicBase64); }
        catch { throw new ArgumentException("lift_missing_credentials"); }
        basic = basicBase64; agent = userAgent;
        http = new HttpClient(handler ?? CreateSafeHandler()) { Timeout = TimeSpan.FromSeconds(18) };
    }

    SocketsHttpHandler CreateSafeHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectCallback = async (ctx, ct) =>
        {
            string host = ctx.DnsEndPoint.Host;
            if (cdn.Contains(host) && IPAddress.TryParse(host, out var staticIp))
                return await ConnectIp(staticIp, ctx.DnsEndPoint.Port, ct);
            var addrs = await Dns.GetHostAddressesAsync(host, ct);
            if (addrs.Length == 0) throw new HttpRequestException("lift_dns_empty");
            if (!cdn.Contains(host))
                foreach (var ip in addrs)
                    if (IsPrivateOrReserved(ip)) throw new InvalidDataException("lift_unapproved_cdn");
            Exception lastErr = null;
            foreach (var ip in addrs.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1))
            {
                try { return await ConnectIp(ip, ctx.DnsEndPoint.Port, ct); }
                catch (Exception ex) when (ex is not OperationCanceledException) { lastErr = ex; }
            }
            throw lastErr ?? new HttpRequestException("lift_connect_failed");
        }
    };

    static async ValueTask<Stream> ConnectIp(IPAddress ip, int port, CancellationToken ct)
    {
        var sock = new Socket(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await sock.ConnectAsync(ip, port, ct); return new NetworkStream(sock, ownsSocket: true); }
        catch { sock.Dispose(); throw; }
    }

    public void Dispose() => http.Dispose();

    static bool IsPrivateOrReserved(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.None) || ip.Equals(IPAddress.IPv6None)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0 || b[0] == 10 || b[0] == 127) return true;
            if (b[0] == 169 && b[1] == 254) return true;
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
            if (b[0] == 192 && b[1] == 168) return true;
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // CGNAT
            if (b[0] >= 224) return true; // multicast/reserved
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal) return true;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true; // ULA fc00::/7
        }
        return false;
    }

    static string NormalizeHost(string raw, bool allowIp = false)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 253) return null;
        string s = raw.Trim();
        if (s.Contains("://", StringComparison.Ordinal))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme != "https" || !string.IsNullOrEmpty(u.UserInfo) || u.Port != 443)
                return null;
            s = u.IdnHost;
        }
        if (s.Contains('*') || s.Contains('/') || s.Contains(':') || s.StartsWith('.') || s.EndsWith('.'))
            return allowIp && IPAddress.TryParse(s, out var ip) ? ip.ToString() : null;
        if (IPAddress.TryParse(s, out var parsed)) return allowIp ? parsed.ToString() : null;
        if (s.All(c => (c >= '0' && c <= '9') || c == '.')) return null; // numeric/octal IPv4 literal
        try { s = Idn.GetAscii(s).ToLowerInvariant(); } catch { return null; }
        if (!s.Contains('.')) return null;
        if (ReservedSuffixes.Any(suf => s.EndsWith(suf, StringComparison.Ordinal))) return null;
        return s;
    }

    public static IReadOnlySet<string> ExtractVideoDomains(JObject playlist)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (playlist?["video_domains"] is not JArray arr) return set;
        foreach (var tok in arr.Take(32))
        {
            if (tok?.Type != JTokenType.String) continue;
            string host = NormalizeHost((string)tok, allowIp: false);
            if (host != null) set.Add(host);
        }
        return set;
    }

    public Uri CheckMedia(string raw, IReadOnlySet<string> playlistDomains = null)
    {
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var u) || u.Scheme != "https" || u.UserInfo != "" || u.Port != 443)
            throw new InvalidDataException("lift_unapproved_cdn");
        string host = u.IdnHost;
        if (cdn.Contains(host)) return u;
        if (IPAddress.TryParse(host, out _) || !host.Contains('.')
            || ReservedSuffixes.Any(suf => host.EndsWith(suf, StringComparison.Ordinal)))
            throw new InvalidDataException("lift_unapproved_cdn");
        if (cdnSuffixes.Any(s => host.Equals(s, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + s, StringComparison.OrdinalIgnoreCase)))
            return u;
        if (playlistDomains != null && playlistDomains.Any(d => host.Equals(d, StringComparison.OrdinalIgnoreCase)
            || host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase)))
            return u;
        throw new InvalidDataException("lift_unapproved_cdn");
    }

    static async Task<string> ReadBounded(HttpResponseMessage response, int limit, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("lift_response_too_large");
        using var input = await response.Content.ReadAsStreamAsync(ct);
        using var output = new MemoryStream(); byte[] buffer = new byte[8192];
        while (true)
        {
            int n = await input.ReadAsync(buffer, ct);
            if (n == 0) break;
            if (output.Length + n > limit) throw new InvalidDataException("lift_response_too_large");
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
        }
        return Encoding.UTF8.GetString(output.ToArray());
    }

    async Task<JObject> Api(string path, CancellationToken ct)
    {
        foreach (var root in api)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, new Uri(root, path));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
                req.Headers.TryAddWithoutValidation("User-Agent", agent);
                using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (r.StatusCode == HttpStatusCode.Unauthorized || r.StatusCode == HttpStatusCode.Forbidden)
                    throw new InvalidDataException("lift_api_credentials_rejected");
                if ((int)r.StatusCode == 429) throw new InvalidDataException("lift_rate_limited");
                if ((int)r.StatusCode >= 500) continue;
                if (!r.IsSuccessStatusCode) throw new InvalidDataException("lift_api_http_" + (int)r.StatusCode);
                var json = JObject.Parse(await ReadBounded(r, MaxJson, ct));
                if (json["error"] != null && json["error"].Type != JTokenType.Null)
                    throw new InvalidDataException("lift_api_error");
                return json;
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        throw new HttpRequestException("lift_api_unavailable");
    }

    public Task<JObject> Search(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || query.Length > 160) throw new ArgumentException("lift_bad_query");
        return Api("search?q=" + Uri.EscapeDataString(query), ct);
    }

    public Task<JObject> Playlist(long item, CancellationToken ct)
    {
        if (item <= 0) throw new ArgumentException("lift_bad_item");
        return Api("playlist?id=" + item, ct);
    }

    public async Task<string> Mpd(string url, CancellationToken ct, IReadOnlySet<string> playlistDomains = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, CheckMedia(url, playlistDomains));
        req.Headers.TryAddWithoutValidation("User-Agent", agent); // No API or Home credentials on CDN.
        using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!r.IsSuccessStatusCode) throw new InvalidDataException("lift_manifest_unavailable");
        var xml = await ReadBounded(r, MaxJson, ct);
        ValidateManifestUrls(xml, req.RequestUri, playlistDomains);
        return xml;
    }

    public async Task<string> HlsMaster(string url, CancellationToken ct, IReadOnlySet<string> playlistDomains = null)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, CheckMedia(url, playlistDomains));
        req.Headers.TryAddWithoutValidation("User-Agent", agent);
        using var r = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!r.IsSuccessStatusCode) throw new InvalidDataException("lift_manifest_unavailable");
        var m3u8 = await ReadBounded(r, MaxJson, ct);
        ValidateHlsUrls(m3u8, req.RequestUri, playlistDomains);
        return m3u8;
    }

    public void ValidateHlsUrls(string m3u8, Uri master, IReadOnlySet<string> playlistDomains = null)
    {
        if (string.IsNullOrWhiteSpace(m3u8) || !m3u8.TrimStart().StartsWith("#EXTM3U", StringComparison.Ordinal))
            throw new InvalidDataException("lift_not_hls");
        var baseUri = CheckMedia(master.AbsoluteUri, playlistDomains);
        foreach (string rawLine in m3u8.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                foreach (Match m in HlsUriAttr.Matches(line))
                    CheckMedia(new Uri(baseUri, m.Groups[1].Value.Trim()).AbsoluteUri, playlistDomains);
                continue;
            }
            CheckMedia(new Uri(baseUri, line).AbsoluteUri, playlistDomains);
        }
    }

    public void ValidateManifestUrls(string xml, Uri manifest, IReadOnlySet<string> playlistDomains = null)
    {
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxJson });
        var doc = XDocument.Load(reader);
        if (doc.Root?.Name.LocalName != "MPD" || (string)doc.Root.Attribute("type") == "dynamic"
            || doc.Descendants().Count(x => x.Name.LocalName == "Period") != 1
            || doc.Descendants().Any(x => x.Name.LocalName == "ContentProtection"))
            throw new InvalidDataException("lift_mpd_layout_unsupported");
        foreach (var a in doc.Descendants().Attributes())
            if (a.Name.NamespaceName == "http://www.w3.org/1999/xlink") throw new InvalidDataException("lift_mpd_xlink_unsupported");
        void Walk(XElement node, Uri parent)
        {
            var bases = node.Elements().Where(x => x.Name.LocalName == "BaseURL").ToArray();
            if (bases.Length > 1) throw new InvalidDataException("lift_multiple_baseurls_unsupported");
            Uri current = bases.Length == 0 ? parent : CheckMedia(new Uri(parent, bases[0].Value.Trim()).AbsoluteUri, playlistDomains);
            foreach (var a in node.Attributes())
                if (a.Name.LocalName is "sourceURL" or "media" or "index" or "initialization")
                    CheckMedia(new Uri(current, a.Value).AbsoluteUri, playlistDomains);
            foreach (var child in node.Elements().Where(x => x.Name.LocalName != "BaseURL"))
            {
                if (child.Name.LocalName is "Location" or "PatchLocation" or "UTCTiming")
                    throw new InvalidDataException("lift_mpd_external_control_unsupported");
                Walk(child, current);
            }
        }
        Walk(doc.Root, CheckMedia(manifest.AbsoluteUri, playlistDomains));
    }
}
