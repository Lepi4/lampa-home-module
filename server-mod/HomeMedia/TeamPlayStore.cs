using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace HomeMedia;

public static class TeamPlayRuntime
{
    public static bool IsEnabled
    {
        get
        {
            string raw = HomeDb.Get("module_teamplay");
            if (raw == "1") return true;
            if (raw == "0") return false;
            return Environment.GetEnvironmentVariable("HOME_TEAMPLAY_DEFAULT") == "1";
        }
    }

    public static int MaxSlots
    {
        get
        {
            string raw = HomeDb.Get("tp_max_slots");
            return int.TryParse(raw, out int v) && v >= 1 && v <= 10 ? v : 2;
        }
    }

    public static void SetEnabled(bool enabled) => HomeDb.Set("module_teamplay", enabled ? "1" : "0");
    public static void SetMaxSlots(int slots) => HomeDb.Set("tp_max_slots", Math.Clamp(slots, 1, 10).ToString());
}

public sealed record TpAuthSession(
    string AccessToken,
    string RefreshToken,
    string UserId,
    string UserLogin,
    string SessionId,
    long AccessExpiresAt,
    long RefreshExpiresAt);

public sealed record TpVariant(string AssetId, int Height, string Label, string Codec, int DurationSec, string[] AudioLanguages, int OrderIdx);

public sealed record TpSlotLease(string Device, int SlotIndex, string AssetId, string Title, long AcquiredAt, long ExpiresAt);

public static class TeamPlayStore
{
    static readonly string keyPath = Path.Combine(Directory.GetCurrentDirectory(), "database", "tp.key");
    static readonly object keyLock = new();
    static byte[] _secret;

    public static void EnsureSchema(SqliteConnection c)
    {
        HomeDb.Exec(c, @"CREATE TABLE IF NOT EXISTS tp_auth (
            id INTEGER PRIMARY KEY CHECK(id=1),
            sealed TEXT NOT NULL,
            account_label TEXT NOT NULL DEFAULT '',
            paired_at INTEGER NOT NULL DEFAULT 0,
            expires_at INTEGER NOT NULL DEFAULT 0,
            last_ok_at INTEGER NOT NULL DEFAULT 0,
            last_error TEXT NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS tp_catalog (
            media TEXT NOT NULL,
            tmdb INTEGER NOT NULL,
            tp_keys_json TEXT NOT NULL DEFAULT '[]',
            slug TEXT NOT NULL DEFAULT '',
            title TEXT NOT NULL DEFAULT '',
            orig_title TEXT NOT NULL DEFAULT '',
            year INTEGER NOT NULL DEFAULT 0,
            variants_json TEXT NOT NULL DEFAULT '[]',
            seasons_json TEXT NOT NULL DEFAULT '[]',
            max_height INTEGER NOT NULL DEFAULT 0,
            voices_json TEXT NOT NULL DEFAULT '[]',
            voices_at INTEGER NOT NULL DEFAULT 0,
            entitled INTEGER NOT NULL DEFAULT 1,
            catalog_hash TEXT NOT NULL DEFAULT '',
            seasons_checked_at INTEGER NOT NULL DEFAULT 0,
            updated_at INTEGER NOT NULL,
            PRIMARY KEY (media, tmdb)
        );
        CREATE INDEX IF NOT EXISTS ix_tp_catalog_voices ON tp_catalog(voices_at);
        CREATE TABLE IF NOT EXISTS tp_movies_raw (
            slug TEXT PRIMARY KEY,
            title TEXT NOT NULL DEFAULT '',
            orig_title TEXT NOT NULL DEFAULT '',
            year INTEGER NOT NULL DEFAULT 0,
            asset_id TEXT NOT NULL DEFAULT '',
            details_url TEXT NOT NULL DEFAULT '',
            updated_at INTEGER NOT NULL
        );");
        try { HomeDb.Exec(c, "ALTER TABLE tp_catalog ADD COLUMN seasons_checked_at INTEGER NOT NULL DEFAULT 0"); } catch { }
    }

    public static JArray CompactSeasons(JArray raw)
    {
        var outArr = new JArray();
        if (raw == null || raw.Count == 0) return outArr;
        foreach (var sObj in raw.Children<JObject>())
        {
            int sn = (int?)sObj["season"] ?? (int?)sObj["s"] ?? 0;
            if (sn <= 0) continue;
            var epsOut = new JArray();
            foreach (var ep in (sObj["episodes"] as JArray ?? new JArray()).Children<JObject>())
            {
                int en = (int?)ep["episode"] ?? (int?)ep["e"] ?? 0;
                string aid = (string)ep["asset_id"] ?? "";
                if (en <= 0 || aid.Length == 0) continue;
                string t = (string)ep["title"] ?? "";
                if (t.Length > 80) t = t.Substring(0, 80);
                var eo = new JObject { ["e"] = en, ["asset_id"] = aid };
                if (t.Length > 0) eo["title"] = t;
                int dur = (int?)ep["duration_sec"] ?? 0;
                if (dur > 0) eo["duration_sec"] = dur;
                epsOut.Add(eo);
            }
            if (epsOut.Count > 0)
                outArr.Add(new JObject { ["s"] = sn, ["episodes"] = epsOut });
        }
        return outArr;
    }

    public static void TouchSeasonsChecked(string media, long tmdb)
        => HomeDb.With(c => HomeDb.Exec(c, "UPDATE tp_catalog SET seasons_checked_at=@now WHERE media=@m AND tmdb=@t", ("@now", HomeDb.Now()), ("@m", media), ("@t", tmdb)));

    static byte[] SecretKey()
    {
        if (_secret != null) return _secret;
        lock (keyLock)
        {
            if (_secret != null) return _secret;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
                if (File.Exists(keyPath))
                {
                    var raw = Convert.FromBase64String(File.ReadAllText(keyPath).Trim());
                    if (raw.Length == 32) { _secret = raw; return _secret; }
                }
                _secret = RandomNumberGenerator.GetBytes(32);
                File.WriteAllText(keyPath, Convert.ToBase64String(_secret));
                return _secret;
            }
            catch
            {
                _secret = RandomNumberGenerator.GetBytes(32);
                return _secret;
            }
        }
    }

    static string Seal(string plain)
    {
        var key = SecretKey();
        var nonce = RandomNumberGenerator.GetBytes(12);
        var pt = Encoding.UTF8.GetBytes(plain);
        var ct = new byte[pt.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, pt, ct, tag);
        return Convert.ToBase64String(nonce) + "." + Convert.ToBase64String(tag) + "." + Convert.ToBase64String(ct);
    }

    static string Unseal(string sealedVal)
    {
        if (string.IsNullOrWhiteSpace(sealedVal)) return null;
        try
        {
            var parts = sealedVal.Split('.');
            if (parts.Length != 3) return null;
            var key = SecretKey();
            var nonce = Convert.FromBase64String(parts[0]);
            var tag = Convert.FromBase64String(parts[1]);
            var ct = Convert.FromBase64String(parts[2]);
            var pt = new byte[ct.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, ct, tag, pt);
            return Encoding.UTF8.GetString(pt);
        }
        catch { return null; }
    }

    public static void SaveAuth(TpAuthSession s)
    {
        string sealedJson = Seal(JsonConvert.SerializeObject(s));
        long now = HomeDb.Now();
        HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO tp_auth(id,sealed,account_label,paired_at,expires_at,last_ok_at,last_error)
            VALUES(1,@sealed,@label,@now,@exp,@now,'')
            ON CONFLICT(id) DO UPDATE SET sealed=excluded.sealed,account_label=excluded.account_label,
              expires_at=excluded.expires_at,last_ok_at=excluded.last_ok_at,last_error=''",
            ("@sealed", sealedJson), ("@label", s.UserLogin ?? ""), ("@now", now), ("@exp", s.AccessExpiresAt)));
    }

    public static TpAuthSession LoadAuth()
    {
        try
        {
            return HomeDb.With(c =>
            {
                var rows = HomeDb.Query(c, "SELECT sealed FROM tp_auth WHERE id=1");
                if (rows.Count == 0) return null;
                string raw = Unseal(rows[0][0] as string);
                return string.IsNullOrEmpty(raw) ? null : JsonConvert.DeserializeObject<TpAuthSession>(raw);
            });
        }
        catch { return null; }
    }

    public static void SetAuthError(string err)
        => HomeDb.With(c => HomeDb.Exec(c, "UPDATE tp_auth SET last_error=@e WHERE id=1", ("@e", (err ?? "").Length > 200 ? err.Substring(0, 200) : (err ?? ""))));

    public static void TouchAuthOk()
        => HomeDb.With(c => HomeDb.Exec(c, "UPDATE tp_auth SET last_ok_at=@now, last_error='' WHERE id=1", ("@now", HomeDb.Now())));

    public static void ClearAuth()
        => HomeDb.With(c => HomeDb.Exec(c, "DELETE FROM tp_auth WHERE id=1"));

    public static object AuthPublicStatus()
    {
        return HomeDb.With(c =>
        {
            var rows = HomeDb.Query(c, "SELECT account_label, paired_at, expires_at, last_ok_at, last_error FROM tp_auth WHERE id=1");
            if (rows.Count == 0) return new { paired = false, account = "", paired_at = 0L, expires_at = 0L, last_ok_at = 0L, last_error = "" };
            var r = rows[0];
            return new
            {
                paired = true,
                account = r[0] as string ?? "",
                paired_at = Convert.ToInt64(r[1]),
                expires_at = Convert.ToInt64(r[2]),
                last_ok_at = Convert.ToInt64(r[3]),
                last_error = r[4] as string ?? ""
            };
        });
    }

    static readonly Regex rResDims = new(@"(\d{3,4})\s*[x×]\s*(\d{3,4})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex rResNum = new(@"(\d{3,4})p\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex rResNumLoose = new(@"\b(2160|1440|1080|720|576|480|360)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex rFhdLbl = new(@"\b(full\s*hd|fhd)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex r4kLbl = new(@"2160|4[kк]|uhd|3840", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static int ParseHeight(string resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return 0;
        if (r4kLbl.IsMatch(resolution)) return 2160;
        var md = rResDims.Match(resolution);
        if (md.Success && int.TryParse(md.Groups[1].Value, out int w) && int.TryParse(md.Groups[2].Value, out int h))
        {
            if (w >= 3800 || h >= 2000) return 2160;
            if (w >= 2400 || h >= 1300) return 1440;
            if (w >= 1900 || h >= 1000) return 1080;
            if (w >= 1260 || h >= 700) return 720;
            return h > 0 ? h : 0;
        }
        var m = rResNum.Match(resolution);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int hp)) return hp;
        if (rFhdLbl.IsMatch(resolution)) return 1080;
        var ml = rResNumLoose.Match(resolution);
        return ml.Success && int.TryParse(ml.Groups[1].Value, out int hl) ? hl : 0;
    }

    public static TpVariant SelectVariant(IEnumerable<TpVariant> variants, int effectiveCap, int minHeight = -1)
    {
        if (variants == null) return null;
        int minH = minHeight < 0 ? TorrentQuality.MinQualityHeight() : minHeight;
        int cap = effectiveCap <= 0 || effectiveCap >= 2160 ? 2160 : effectiveCap;
        var list = variants.Where(v => v != null && !string.IsNullOrEmpty(v.AssetId)).OrderBy(v => v.OrderIdx).ToList();
        var eligible = list.Where(v =>
        {
            int h = v.Height > 0 ? v.Height : ParseHeight(v.Label ?? "");
            if (h <= 0) return minH <= 0 && !r4kLbl.IsMatch(v.Label ?? "");
            if (minH > 0 && h < minH) return false;
            return h <= cap;
        }).ToList();
        if (eligible.Count == 0) return null;
        // Prefer variants that advertise Russian audio ("rus" / "ru") when available
        var ru = eligible.Where(v => v.AudioLanguages == null || v.AudioLanguages.Length == 0 || v.AudioLanguages.Any(l => l.StartsWith("ru", StringComparison.OrdinalIgnoreCase))).ToList();
        var pool = ru.Count > 0 ? ru : eligible;
        int maxH = pool.Max(v => v.Height > 0 ? v.Height : ParseHeight(v.Label ?? ""));
        // Tie-breaker: pick the FIRST variant in catalog order
        return pool.FirstOrDefault(v => (v.Height > 0 ? v.Height : ParseHeight(v.Label ?? "")) == maxH);
    }

    public static List<TpVariant> ParseVariants(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            var arr = JArray.Parse(json);
            var list = new List<TpVariant>();
            int idx = 0;
            foreach (var x in arr.Children<JObject>())
            {
                string aid = (string)x["asset_id"] ?? "";
                if (aid.Length == 0) continue;
                int h = (int?)x["height"] ?? ParseHeight((string)x["resolution"] ?? (string)x["label"]);
                string label = (string)x["label"] ?? (string)x["resolution"] ?? (h > 0 ? h + "p" : "");
                string codec = (string)x["codec"] ?? "";
                int dur = (int?)x["duration_sec"] ?? 0;
                var langs = (x["audio_languages"] as JArray)?.Select(t => (string)t ?? "").Where(s => s.Length > 0).ToArray() ?? Array.Empty<string>();
                list.Add(new TpVariant(aid, h, label, codec, dur, langs, (int?)x["order_idx"] ?? idx));
                idx++;
            }
            return list;
        }
        catch { return new(); }
    }

    public sealed record CatalogEntry(
        string Media, long Tmdb, string Slug, string Title, string OrigTitle, int Year,
        List<TpVariant> Variants, JArray Seasons, int MaxHeight, string[] Voices, long VoicesAt, bool Entitled, long UpdatedAt);

    public static CatalogEntry Get(string media, long tmdb)
    {
        if ((media != "movie" && media != "tv") || tmdb <= 0) return null;
        return HomeDb.With(c =>
        {
            var rows = HomeDb.Query(c, @"SELECT slug,title,orig_title,year,variants_json,seasons_json,max_height,voices_json,voices_at,entitled,updated_at
                FROM tp_catalog WHERE media=@m AND tmdb=@t", ("@m", media), ("@t", tmdb));
            if (rows.Count == 0) return null;
            var r = rows[0];
            var vars = ParseVariants(r[4] as string);
            JArray seasons;
            try { seasons = JArray.Parse((r[5] as string) ?? "[]"); } catch { seasons = new JArray(); }
            string[] voices;
            try { voices = JsonConvert.DeserializeObject<string[]>((r[7] as string) ?? "[]") ?? Array.Empty<string>(); } catch { voices = Array.Empty<string>(); }
            return new CatalogEntry(
                media, tmdb, r[0] as string ?? "", r[1] as string ?? "", r[2] as string ?? "",
                Convert.ToInt32(r[3]), vars, seasons, Convert.ToInt32(r[6]), voices,
                Convert.ToInt64(r[8]), Convert.ToInt64(r[9]) != 0, Convert.ToInt64(r[10]));
        });
    }

    public static Dictionary<string, CatalogEntry> GetBatch(IEnumerable<(string media, long tmdb)> keys)
    {
        var outMap = new Dictionary<string, CatalogEntry>();
        var list = keys.Where(k => (k.media == "movie" || k.media == "tv") && k.tmdb > 0).Distinct().ToList();
        if (list.Count == 0) return outMap;
        HomeDb.With(c =>
        {
            foreach (var grp in list.GroupBy(x => x.media))
            {
                string m = grp.Key;
                var ids = grp.Select(x => x.tmdb).Distinct().ToList();
                for (int off = 0; off < ids.Count; off += 200)
                {
                    var chunk = ids.Skip(off).Take(200).ToList();
                    string inSql = string.Join(",", chunk);
                    var rows = HomeDb.Query(c, $@"SELECT tmdb,slug,title,orig_title,year,variants_json,seasons_json,max_height,voices_json,voices_at,entitled,updated_at
                        FROM tp_catalog WHERE media=@m AND tmdb IN ({inSql})", ("@m", m));
                    foreach (var r in rows)
                    {
                        long t = Convert.ToInt64(r[0]);
                        JArray seasons;
                        try { seasons = JArray.Parse((r[6] as string) ?? "[]"); } catch { seasons = new JArray(); }
                        string[] voices;
                        try { voices = JsonConvert.DeserializeObject<string[]>((r[8] as string) ?? "[]") ?? Array.Empty<string>(); } catch { voices = Array.Empty<string>(); }
                        outMap[$"{m}:{t}"] = new CatalogEntry(
                            m, t, r[1] as string ?? "", r[2] as string ?? "", r[3] as string ?? "",
                            Convert.ToInt32(r[4]), ParseVariants(r[5] as string), seasons, Convert.ToInt32(r[7]),
                            voices, Convert.ToInt64(r[9]), Convert.ToInt64(r[10]) != 0, Convert.ToInt64(r[11]));
                    }
                }
            }
        });
        return outMap;
    }

    public static bool HasEligibleVariant(CatalogEntry e, int effectiveCap)
    {
        if (e == null || !e.Entitled) return false;
        if (e.Media == "tv") return e.Seasons != null && e.Seasons.Count > 0;
        if (e.Variants.Count == 0) return false;
        return SelectVariant(e.Variants, effectiveCap) != null;
    }

    public static HashSet<(int s, int e)> EpisodeSet(CatalogEntry e)
    {
        var set = new HashSet<(int, int)>();
        if (e?.Seasons == null) return set;
        foreach (var sObj in e.Seasons.Children<JObject>())
        {
            int sn = (int?)sObj["season"] ?? (int?)sObj["s"] ?? 0;
            if (sn <= 0) continue;
            foreach (var ep in (sObj["episodes"] as JArray ?? new JArray()).Children<JObject>())
            {
                int en = (int?)ep["episode"] ?? (int?)ep["e"] ?? 0;
                if (en > 0) set.Add((sn, en));
            }
        }
        return set;
    }

    public static void UpsertCatalog(string media, long tmdb, string slug, string title, string origTitle, int year, JArray variants, JArray seasons, string catalogHash = "", bool entitled = true)
    {
        seasons = media == "tv" ? CompactSeasons(seasons) : new JArray();
        int maxH = 0;
        if (variants != null)
            foreach (var v in variants.Children<JObject>())
            {
                int h = (int?)v["height"] ?? ParseHeight((string)v["resolution"] ?? (string)v["label"]);
                if (h > maxH) maxH = h;
            }
        if (media == "tv" && maxH == 0) maxH = 1080;
        HomeDb.With(c => HomeDb.Exec(c, @"INSERT INTO tp_catalog(media,tmdb,slug,title,orig_title,year,variants_json,seasons_json,max_height,entitled,catalog_hash,updated_at)
            VALUES(@m,@t,@slug,@title,@orig,@year,@vj,@sj,@mh,@ent,@ch,@now)
            ON CONFLICT(media,tmdb) DO UPDATE SET
              slug=CASE WHEN excluded.slug<>'' THEN excluded.slug ELSE tp_catalog.slug END,
              title=CASE WHEN excluded.title<>'' THEN excluded.title ELSE tp_catalog.title END,
              orig_title=CASE WHEN excluded.orig_title<>'' THEN excluded.orig_title ELSE tp_catalog.orig_title END,
              year=CASE WHEN excluded.year>0 THEN excluded.year ELSE tp_catalog.year END,
              variants_json=CASE WHEN excluded.variants_json<>'[]' THEN excluded.variants_json ELSE tp_catalog.variants_json END,
              seasons_json=CASE WHEN excluded.seasons_json<>'[]' THEN excluded.seasons_json ELSE tp_catalog.seasons_json END,
              max_height=CASE WHEN excluded.max_height>0 THEN excluded.max_height ELSE tp_catalog.max_height END,
              entitled=excluded.entitled,
              catalog_hash=excluded.catalog_hash,
              updated_at=excluded.updated_at",
            ("@m", media), ("@t", tmdb), ("@slug", slug ?? ""), ("@title", title ?? ""), ("@orig", origTitle ?? ""),
            ("@year", year), ("@vj", (variants ?? new JArray()).ToString(Formatting.None)),
            ("@sj", (seasons ?? new JArray()).ToString(Formatting.None)),
            ("@mh", maxH), ("@ent", entitled ? 1 : 0), ("@ch", catalogHash ?? ""), ("@now", HomeDb.Now())));
        int mask = 0;
        if (variants != null)
            foreach (var v in variants.Children<JObject>())
                mask |= CatalogRegistry.HeightMask((int?)v["height"] ?? ParseHeight((string)v["resolution"] ?? (string)v["label"]));
        if (media == "tv" && mask == 0) mask = CatalogRegistry.HeightMask(1080);
        bool hasResolved = (media == "movie" && variants != null && variants.Count > 0) || (media == "tv" && seasons != null && seasons.Count > 0);
        if (!entitled || hasResolved)
            CatalogRegistry.UpsertTeamPlaySignal(media, tmdb, entitled ? 1 : 0, mask, entitled);
    }

    public static void UpdateVoices(string media, long tmdb, IEnumerable<string> voices)
    {
        var arr = (voices ?? Array.Empty<string>()).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(20).ToArray();
        HomeDb.With(c => HomeDb.Exec(c, "UPDATE tp_catalog SET voices_json=@v, voices_at=@now WHERE media=@m AND tmdb=@t",
            ("@v", JsonConvert.SerializeObject(arr)), ("@now", HomeDb.Now()), ("@m", media), ("@t", tmdb)));
    }

    public static (string slug, string detailsUrl, string assetId)? FindRawMovie(string title, string origTitle, int year)
    {
        string norm1 = NormTitle(title);
        string norm2 = NormTitle(origTitle);
        if (norm1.Length == 0 && norm2.Length == 0) return null;
        return HomeDb.With(c =>
        {
            var rows = year > 0
                ? HomeDb.Query(c, "SELECT slug, title, orig_title, year, asset_id, details_url FROM tp_movies_raw WHERE year BETWEEN @y1 AND @y2", ("@y1", year - 1), ("@y2", year + 1))
                : HomeDb.Query(c, "SELECT slug, title, orig_title, year, asset_id, details_url FROM tp_movies_raw LIMIT 5000");
            foreach (var r in rows)
            {
                string rt = NormTitle(r[1] as string ?? "");
                string ro = NormTitle(r[2] as string ?? "");
                bool match = (norm1.Length >= 2 && (rt == norm1 || ro == norm1))
                          || (norm2.Length >= 2 && (rt == norm2 || ro == norm2));
                if (match) return ((string)r[0], (string)r[5], (string)r[4]);
            }
            return ((string, string, string)?)null;
        });
    }

    public static string NormTitle(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        return Regex.Replace(s.ToLowerInvariant().Replace('ё', 'е'), @"[^\p{L}\p{N}]+", "");
    }

    public static object Stats()
    {
        return HomeDb.With(c =>
        {
            int movies = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM tp_catalog WHERE media='movie'")[0][0]);
            int series = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM tp_catalog WHERE media='tv'")[0][0]);
            int rawMovies = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM tp_movies_raw")[0][0]);
            int withVoices = Convert.ToInt32(HomeDb.Query(c, "SELECT COUNT(*) FROM tp_catalog WHERE voices_at > 0")[0][0]);
            return new { movies, series, raw_movies = rawMovies, with_voices = withVoices };
        });
    }
}

public static class TeamPlaySlots
{
    const long LeaseTtlMs = 6 * 60_000L;
    static readonly object gate = new();
    static readonly Dictionary<string, TpSlotLease> active = new();

    static void Prune(long now)
    {
        foreach (var k in active.Where(kv => kv.Value.ExpiresAt <= now).Select(kv => kv.Key).ToList())
            active.Remove(k);
    }

    public static (bool ok, TpSlotLease lease, List<TpSlotLease> busy) Acquire(string device, string assetId, string title, bool forceTakeover = false)
    {
        string dev = string.IsNullOrWhiteSpace(device) ? "unknown" : device;
        int maxSlots = TeamPlayRuntime.MaxSlots;
        long now = HomeDb.Now();
        lock (gate)
        {
            Prune(now);
            if (active.TryGetValue(dev, out var existing))
            {
                var renewed = existing with { AssetId = assetId, Title = title ?? existing.Title, ExpiresAt = now + LeaseTtlMs };
                active[dev] = renewed;
                return (true, renewed, active.Values.ToList());
            }
            if (active.Count >= maxSlots)
            {
                if (!forceTakeover) return (false, null, active.Values.ToList());
                var oldest = active.Values.OrderBy(x => x.ExpiresAt).First();
                active.Remove(oldest.Device);
            }
            var usedIdx = new HashSet<int>(active.Values.Select(x => x.SlotIndex));
            int slotIdx = 0;
            while (usedIdx.Contains(slotIdx)) slotIdx++;
            var lease = new TpSlotLease(dev, slotIdx, assetId, title ?? "", now, now + LeaseTtlMs);
            active[dev] = lease;
            return (true, lease, active.Values.ToList());
        }
    }

    public static bool Heartbeat(string device)
    {
        if (string.IsNullOrWhiteSpace(device)) return false;
        long now = HomeDb.Now();
        lock (gate)
        {
            Prune(now);
            if (!active.TryGetValue(device, out var existing)) return false;
            active[device] = existing with { ExpiresAt = now + LeaseTtlMs };
            return true;
        }
    }

    public static void Release(string device)
    {
        if (string.IsNullOrWhiteSpace(device)) return;
        lock (gate) { active.Remove(device); }
    }

    public static void ReleaseAll() { lock (gate) { active.Clear(); } }

    static readonly System.Net.Http.HttpClient cmHttp = new(new System.Net.Http.SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = TimeSpan.FromMilliseconds(1500) };
    static long tvCachedAt;
    static long tvLastOkAt;
    static int tvCachedCount;
    static List<string> tvCachedClients = new();
    static readonly object tvLock = new();

    public static (int count, List<string> clients) TvTeamLiveCached()
    {
        lock (tvLock) { return (tvCachedCount, new List<string>(tvCachedClients)); }
    }

    public static async System.Threading.Tasks.Task<(int count, List<string> clients)> CountTvTeamLiveAsync()
    {
        long now = HomeDb.Now();
        lock (tvLock)
        {
            if (tvCachedAt > 0 && now - tvCachedAt < 10_000)
                return (tvCachedCount, new List<string>(tvCachedClients));
        }
        int count = 0;
        var clients = new List<string>();
        bool cmConfigured = false;
        bool fetchOk = false;
        try
        {
            string cmUrl = ((string)TvStore.Config()["url"] ?? "").Trim().TrimEnd('/');
            if (cmUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                cmConfigured = true;
                string raw = await cmHttp.GetStringAsync(cmUrl + "/tsb/status");
                var j = JObject.Parse(raw);
                var ips = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                int anonymousClients = 0;
                foreach (var s in (j["sessions"] as JArray ?? new JArray()).Children<JObject>())
                {
                    string srcName = ((string)s["source_name"] ?? "").ToLowerInvariant();
                    if (!srcName.Contains("tvteam")) continue;
                    int cli = (int?)s["clients"] ?? 0;
                    if (cli <= 0) continue;
                    var cip = s["client_ips"] as JArray;
                    if (cip != null && cip.Count > 0)
                    {
                        foreach (var ip in cip)
                        {
                            string sip = ((string)ip ?? "").Trim();
                            if (sip.Length > 0) ips.Add(sip);
                        }
                    }
                    else anonymousClients += cli;
                }
                count = ips.Count + anonymousClients;
                clients = ips.ToList();
                fetchOk = true;
            }
        }
        catch { }
        lock (tvLock)
        {
            if (fetchOk || !cmConfigured)
            {
                tvCachedAt = now;
                tvLastOkAt = now;
                tvCachedCount = count;
                tvCachedClients = clients;
                return (count, clients);
            }
            // Transient CM failure: keep previous count up to 60s from last GOOD read, retry in ~4s
            if (tvLastOkAt > 0 && now - tvLastOkAt < 60_000)
            {
                tvCachedAt = now - 6_000;
                return (tvCachedCount, new List<string>(tvCachedClients));
            }
            tvCachedAt = now - 6_000;
            tvCachedCount = 0;
            tvCachedClients = new List<string>();
            return (0, new List<string>());
        }
    }

    public static async System.Threading.Tasks.Task<(bool full, int used, int vodUsed, int tvUsed, int maxSlots, List<string> tvClients)> TotalStatusAsync(string device = null)
    {
        var (tvUsed, tvClients) = await CountTvTeamLiveAsync();
        int maxSlots = TeamPlayRuntime.MaxSlots;
        long now = HomeDb.Now();
        lock (gate)
        {
            Prune(now);
            int vodUsed = active.Count;
            bool hasOwn = !string.IsNullOrWhiteSpace(device) && active.ContainsKey(device);
            int used = vodUsed + tvUsed;
            bool full = !hasOwn && used >= maxSlots;
            return (full, used, vodUsed, tvUsed, maxSlots, tvClients);
        }
    }

    public static (bool ok, TpSlotLease lease, List<TpSlotLease> busy, int tvUsed) AcquireWithTv(string device, string assetId, string title, int tvUsed, bool forceTakeover = false)
    {
        string dev = string.IsNullOrWhiteSpace(device) ? "unknown" : device;
        int maxSlots = TeamPlayRuntime.MaxSlots;
        long now = HomeDb.Now();
        lock (gate)
        {
            Prune(now);
            if (active.TryGetValue(dev, out var existing))
            {
                var renewed = existing with { AssetId = assetId, Title = title ?? existing.Title, ExpiresAt = now + LeaseTtlMs };
                active[dev] = renewed;
                return (true, renewed, active.Values.ToList(), tvUsed);
            }
            if (active.Count + tvUsed >= maxSlots)
            {
                if (!forceTakeover || active.Count == 0) return (false, null, active.Values.ToList(), tvUsed);
                var oldest = active.Values.OrderBy(x => x.ExpiresAt).First();
                active.Remove(oldest.Device);
            }
            var usedIdx = new HashSet<int>(active.Values.Select(x => x.SlotIndex));
            int slotIdx = 0;
            while (usedIdx.Contains(slotIdx)) slotIdx++;
            var lease = new TpSlotLease(dev, slotIdx, assetId, title ?? "", now, now + LeaseTtlMs);
            active[dev] = lease;
            return (true, lease, active.Values.ToList(), tvUsed);
        }
    }

    public static List<TpSlotLease> Snapshot()
    {
        long now = HomeDb.Now();
        lock (gate)
        {
            Prune(now);
            return active.Values.OrderBy(x => x.SlotIndex).ToList();
        }
    }
}
