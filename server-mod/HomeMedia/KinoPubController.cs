using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Shared;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

// Состояние kino.pub на сервере. Каждый профиль — отдельное «устройство» в аккаунте со своими
// настройками (HEVC/HDR/4K) и своим токеном. Клиент выбирает профиль, остальное делает сервер.
public static class KpStore
{
    // Единственный адрес API, как у watch.kino 2.32. Запасные api.srvkp.com и api.service-kp.com не вызываем.
    const string ApiHost = "https://kino.watch";
    public static string Api => ApiHost;

    // Карточка устройства в аккаунте: название всегда «Android kino.watch».
    public const string AppAgent = "Android kino.watch";
    public const string AppVersion = "2.32";
    // Профилю достаётся одна приставка и больше не меняется.
    // Build — ro.build.id. Он входит в User-Agent HttpURLConnection и берётся у этой модели, не у сервера.
    // У четырёх моделей из каталога приложения прошивку с устройства не снимали, поэтому Build пустой.
    static readonly (string Model, string Release, string Marketing, string User, string Build)[] Boxes =
    {
        ("SHIELD Android TV", "11", "NVidia SHIELD Android TV", "SHIELD", "RQ1A.210105.003"),
        ("MIBOX4", "9", "Xiaomi MiBox S", "Mi Box S", ""),
        ("Chromecast", "12", "Google Chromecast Google TV", "Chromecast", ""),
        ("BRAVIA 4K GB ATV3", "10", "Sony BRAVIA 4K GB ATV3", "BRAVIA", ""),
        ("MiTV-AFKR0", "12", "Xiaomi Xiaomi TV Box S (2nd Gen)", "Xiaomi TV Box", ""),
        // Детская TOX3 Plus, Android 11. Рукопожатие и ro.build.id сняты с приставки.
        ("TOX3_Plus", "11", "TOX3 TOX3 Plus", "TOX", "RD2A.211001.002"),
        // Домашний телевизор: MiTV-MOOQ1, Android 11. Рукопожатие и ro.build.id сняты с телевизора.
        ("MiTV-MOOQ1", "11", "Xiaomi MiTV-MOOQ1", "Xiaomi", "RTM4.220307.164"),
        // Dune Magic 4K Plus в сети «Коробка»: model tv175r, Android 9. ro.build.id снят с приставки.
        ("tv175r", "9", "Dune Magic 4K Plus", "Dune", "PPR1.180610.011"),
    };
    public static (string Model, string Release, string Marketing, string User, string Build)[] BoxesPublic() => Boxes;
    static readonly Random boxRandom = new();
    const string AppClientId = "android";
    // Публичный client_secret из этого же APK, в трёх запросах oauth2/device.
    const string AppClientSecret = "rcaqh7wodackn9ll1uggvqkx2iib6umh";

    static string NewAndroidId() => Guid.NewGuid().ToString("N").Substring(0, 16).ToUpperInvariant();

    // Пустому профилю или старому отпечатку Kodi/AndroidTV назначается одна из пяти приставок.
    static bool HasBox(JObject profile)
    {
        string id = (string)profile?["android_id"];
        string model = (string)profile?["device_model"];
        return !string.IsNullOrEmpty(id) && id.Length == 16 && Boxes.Any(b => b.Model == model);
    }

    public static bool EnsureBox(JObject profile, int? pick = null)
    {
        if (profile == null || HasBox(profile)) return false;
        var box = Boxes[(pick ?? boxRandom.Next(Boxes.Length)) % Boxes.Length];
        profile["android_id"] = NewAndroidId();
        profile["device_model"] = box.Model;
        profile["device_release"] = box.Release;
        profile["device_build"] = box.Build;
        profile["device_hardware"] = box.Marketing + " (" + box.Model + ")";
        profile["device_user"] = box.User;
        profile["device_software"] = "Android" + box.Release;
        profile["device_title"] = box.User;
        return true;
    }

    public static bool SetBox(JObject profile, string model)
    {
        if (profile == null || string.IsNullOrEmpty(model)) return false;
        int at = Array.FindIndex(Boxes, b => b.Model == model);
        if (at < 0) return false;
        string id = (string)profile["android_id"];
        if (string.IsNullOrEmpty(id) || id.Length != 16) profile["android_id"] = NewAndroidId();
        var box = Boxes[at];
        profile["device_model"] = box.Model;
        profile["device_release"] = box.Release;
        profile["device_build"] = box.Build;
        profile["device_hardware"] = box.Marketing + " (" + box.Model + ")";
        profile["device_user"] = box.User;
        profile["device_software"] = "Android" + box.Release;
        profile["device_title"] = box.User;
        return true;
    }

    // Профиль можно занять, если он ещё ничей или уже закреплён за этой приставкой.
    public static bool CanUse(string profile, string dev)
    {
        var p = Profile(Load(), profile);
        if (p == null || string.IsNullOrEmpty(dev)) return false;
        string bound = (string)p["device_bound"];
        return string.IsNullOrEmpty(bound) || bound == dev;
    }

    static Dictionary<string, string> deviceNames;
    static string HardwareName(string model)
    {
        if (deviceNames == null)
        {
            deviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                string dir = string.IsNullOrEmpty(ModInit.modpath) ? Path.Combine(Directory.GetCurrentDirectory(), "mods", "HomeMedia") : ModInit.modpath;
                var map = JObject.Parse(File.ReadAllText(Path.Combine(dir, "kp-devices.json")));
                foreach (var prop in map.Properties()) deviceNames[prop.Name] = (string)prop.Value ?? "";
            }
            catch { }
        }
        if (deviceNames.TryGetValue(model, out var name) && !string.IsNullOrEmpty(name))
            return name + " (" + model + ")";
        return model;
    }

    // Данные приставки, как их собирает watch.kino: модель, выпуск, ANDROID_ID. Карточка — из списка приложения.
    public static bool Adopt(string profile, string dev, string model, string release, string androidId, string build)
    {
        model = Clean(model);
        release = Clean(release);
        androidId = Clean(androidId).ToUpperInvariant();
        build = Clean(build);
        if (string.IsNullOrEmpty(model) || string.IsNullOrEmpty(release)) return false;
        if (androidId.Length < 8 || androidId.Length > 16 || androidId.Any(c => !Uri.IsHexDigit(c))) return false;
        var o = Load();
        var p = Profile(o, profile);
        if (p == null) return false;
        string bound = (string)p["device_bound"];
        if (!string.IsNullOrEmpty(bound) && bound != dev) return false;
        p["device_model"] = model;
        p["device_release"] = release;
        p["device_build"] = build;
        p["android_id"] = androidId;
        p["device_software"] = "Android" + release;
        p["device_hardware"] = HardwareName(model);
        p["device_source"] = "device";
        p["device_bound"] = dev;
        Write(o);
        return true;
    }

    public static void RememberUser(string profile, string body)
    {
        string name = null;
        try { name = (string)JObject.Parse(body)["user"]?["username"]; } catch { }
        name = Clean(name);
        if (string.IsNullOrEmpty(name)) return;
        var o = Load();
        var p = Profile(o, profile);
        if (p == null) return;
        p["device_user"] = name;
        Write(o);
    }

    static JObject BoxProfile(string profile)
    {
        var cfg = Load();
        return Profile(cfg, string.IsNullOrEmpty(profile) ? DefaultProfile : profile) ?? Profile(cfg, DefaultProfile);
    }

    // User-Agent API: kino.watch/2.32 device/<модель> os/Android<выпуск> id/<ANDROID_ID> username/<имя аккаунта>
    public static string ApiAgent(string profile = null)
    {
        var p = BoxProfile(profile);
        if (p == null) return "kino.watch/" + AppVersion;
        return "kino.watch/" + AppVersion
            + " device/" + Clean((string)p["device_model"])
            + " os/Android" + Clean((string)p["device_release"])
            + " id/" + Clean((string)p["android_id"]).ToUpperInvariant()
            + " username/" + Clean((string)p["device_user"]);
    }

    // Плеер watch.kino 2.32: Util.getUserAgent(context, "kino.watch") и библиотека AndroidXMedia3/1.11.1.
    // Выпуск Android берётся у профиля. Модель в эту строку приложение не пишет.
    public const string PlayerVersion = "2.32";
    public const string PlayerMedia = "AndroidXMedia3/1.11.1";
    public static string PlayerAgent(string profile = null)
    {
        var p = BoxProfile(profile);
        string release = Clean((string)p?["device_release"]);
        if (string.IsNullOrEmpty(release)) release = "11";
        return "kino.watch/" + PlayerVersion + " (Linux;Android " + release + ") " + PlayerMedia;
    }
    public const string UA = AppAgent;

    public static string Clean(string s) => (s ?? "").Replace("\n", "").Replace("\r", "").Replace("\u00a0", "");

    // Вход и обновление токена — как у приложения: POST на oauth2/device, параметры в адресе, клиент android.
    public static string DeviceUrl(string grant, string extra = null)
    {
        var q = "grant_type=" + Uri.EscapeDataString(grant)
            + "&client_id=" + AppClientId
            + "&client_secret=" + AppClientSecret;
        if (!string.IsNullOrEmpty(extra)) q += "&" + extra;
        return Api + "/oauth2/device?" + q;
    }
    public const string DefaultProfile = "main";

    static readonly string path = Path.Combine(Directory.GetCurrentDirectory(), "database", "kinopub.json");
    static readonly object fileLock = new();
    static JObject DefaultProfiles() => new JObject
    {
        ["main"] = new JObject
        {
            ["label"] = "1080",
            ["device_title"] = AppAgent,
            ["preset"] = new JObject { ["supportHevc"] = 1, ["supportHdr"] = 0, ["support4k"] = 0 }
        },
        ["uhd"] = new JObject
        {
            ["label"] = "4K",
            ["device_title"] = AppAgent,
            ["preset"] = new JObject { ["supportHevc"] = 1, ["supportHdr"] = 1, ["support4k"] = 1 }
        }
    };

    public static JObject Load()
    {
        lock (fileLock)
        {
            JObject o = null;
            try { if (File.Exists(path)) o = JObject.Parse(File.ReadAllText(path)); } catch { }
            o ??= new JObject();

            bool dirty = false;
            void def(string k, string v) { if (o[k] == null) { o[k] = v; dirty = true; } }
            def("client_id", AppClientId);
            def("client_secret", AppClientSecret);
            def("proxy", Environment.GetEnvironmentVariable("HOME_KP_PROXY") ?? "");   // например socks5://user:pass@host:port; пусто — напрямую
            // какой кодек оставлять в мастер-плейлисте, если есть оба: hevc | h264 | both
            def("prefer_codec", "hevc");

            if (o["profiles"] == null) { o["profiles"] = DefaultProfiles(); dirty = true; }
            void qualityName(string id, string label)
            {
                if (o["profiles"][id] is JObject profile && (string)profile["label"] != label)
                {
                    profile["label"] = label;
                    dirty = true;
                }
            }
            qualityName("main", "1080");
            qualityName("uhd", "4K");
            // Модель не назначается сама: её присылает приставка в момент привязки.

            // миграция: токен из первой версии (один общий) переезжает в профиль main
            if (o["access_token"] != null)
            {
                var main = (JObject)o["profiles"][DefaultProfile];
                if (main != null && main["access_token"] == null)
                {
                    main["access_token"] = o["access_token"];
                    main["refresh_token"] = o["refresh_token"];
                    main["expires_at"] = o["expires_at"];
                }
                o.Remove("access_token"); o.Remove("refresh_token"); o.Remove("expires_at");
                foreach (var k in new[] { "device_title", "device_hardware", "device_software" }) o.Remove(k);
                dirty = true;
            }

            if (dirty) Write(o);
            return o;
        }
    }

    public static void Write(JObject o)
    {
        lock (fileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, o.ToString(Formatting.Indented));
        }
    }

    public static JObject Profile(JObject cfg, string profile) => cfg["profiles"]?[profile] as JObject;

    // fallback: профиль необязателен — если запрошенный не подключён, берём любой подключённый.
    // Для входа/сброса/статуса (fallback=false) профиль нужен ровно тот, что запросили.
    public static string ResolveProfile(string requested, bool fallback = true)
    {
        var cfg = Load();
        string want = !string.IsNullOrEmpty(requested) && Profile(cfg, requested) != null ? requested : DefaultProfile;
        if (!fallback || HasToken(want)) return want;

        foreach (var p in ((JObject)cfg["profiles"]).Properties())
            if (!string.IsNullOrEmpty((string)p.Value["access_token"])) return p.Name;

        return want;
    }

    // Legacy callers can finish gracefully without an upstream request.
    public static Task<(int code, string body)> Send(HttpMethod method, string url, string bearer = null,
        HttpContent content = null, string profile = null)
        => Task.FromResult((410, "{\"error\":\"open_kinopub_in_browser\"}"));
    public static Task<(int code, string body)> PostForm(string url, Dictionary<string, string> form, string bearer = null)
        => Send(HttpMethod.Post, url, bearer, new FormUrlEncodedContent(form));

    public static Task<(int code, string body)> PostJson(string url, object data, string bearer)
        => Send(HttpMethod.Post, url, bearer, new StringContent(JsonConvert.SerializeObject(data), Encoding.UTF8, "application/json"));

    static readonly Dictionary<string, (string code, DateTime until)> pending = new();

    public static void SetPending(string profile, string code, int expiresIn)
    {
        lock (pending) pending[profile] = (code, DateTime.UtcNow.AddSeconds(expiresIn));
    }

    public static string GetPending(string profile)
    {
        lock (pending)
            return pending.TryGetValue(profile, out var p) && DateTime.UtcNow < p.until ? p.code : null;
    }

    public static void SaveTokens(string profile, JObject t)
    {
        var o = Load();
        var p = Profile(o, profile);
        // вход после отключения (токена не было) — новое «поколение» аккаунта; обычное обновление токена его не меняет
        if (string.IsNullOrEmpty((string)p["access_token"]) || string.IsNullOrEmpty((string)p["acct_gen"])) p["acct_gen"] = Guid.NewGuid().ToString("N").Substring(0, 12);
        p["access_token"] = (string)t["access_token"];
        p["refresh_token"] = (string)t["refresh_token"];
        p["expires_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (long)(t["expires_in"] ?? 3600);
        Write(o);
    }

    // Поколение аккаунта профиля: меняется при входе после отключения/смене аккаунта. Нужно для ключа резервного кэша ответов.
    // У уже подключённого профиля без метки она создаётся при первом обращении.
    public static string AcctGen(string profile)
    {
        lock (fileLock)
        {
            var o = Load();
            var p = Profile(o, profile);
            if (string.IsNullOrEmpty((string)p?["access_token"])) return null;
            string g = (string)p["acct_gen"];
            if (string.IsNullOrEmpty(g)) { g = Guid.NewGuid().ToString("N").Substring(0, 12); p["acct_gen"] = g; Write(o); }
            return g;
        }
    }

    public static bool HasToken(string profile) => false;

    public static Task<string> Token(string profile, bool force = false) => Task.FromResult<string>(null);
    static int SettingInt(JToken node, int fallback)
    {
        if (node == null) return fallback;
        if (node.Type == JTokenType.Integer) return node.Value<int>();
        if (node.Type == JTokenType.Boolean) return node.Value<bool>() ? 1 : 0;
        var value = node["value"];
        if (value is JArray list)
        {
            foreach (var item in list)
                if (item["selected"]?.Value<bool>() == true) return item["id"]?.Value<int>() ?? fallback;
            return fallback;
        }
        if (value == null) return fallback;
        if (value.Type == JTokenType.Boolean) return value.Value<bool>() ? 1 : 0;
        if (value.Type == JTokenType.Integer) return value.Value<int>();
        return fallback;
    }

    // Подпись приставки и пресет качества. Форма та же, что шлёт приложение: восемь полей, не JSON.
    // Тип потока и сервер берутся с уже сохранённого устройства, чтобы вход не переключал площадку.
    public static async Task<bool> ApplyPreset(string profile)
    {
        var o = Load();
        var p = Profile(o, profile);
        string tok = await Token(profile);
        if (p == null || tok == null) return false;

        try
        {
            await PostForm(Api + "/v1/device/notify", new()
            {
                ["title"] = AppAgent,
                ["hardware"] = Clean((string)p["device_hardware"]),
                ["software"] = Clean((string)p["device_software"]),
            }, tok);

            var (code, body) = await Send(HttpMethod.Get, Api + "/v1/device/info", tok, profile: profile);
            if (code != 200) return false;
            var device = JObject.Parse(body)["device"];
            long id = (long)device["id"];
            var settings = device["settings"];
            var preset = p["preset"] as JObject;

            var (c2, _) = await PostForm($"{Api}/v1/device/{id}/settings", new()
            {
                ["supportSsl"] = SettingInt(settings?["supportSsl"], 1).ToString(),
                ["supportHevc"] = ((int?)preset?["supportHevc"] ?? SettingInt(settings?["supportHevc"], 1)).ToString(),
                ["supportHdr"] = ((int?)preset?["supportHdr"] ?? SettingInt(settings?["supportHdr"], 0)).ToString(),
                ["support4k"] = ((int?)preset?["support4k"] ?? SettingInt(settings?["support4k"], 0)).ToString(),
                ["mixedPlaylist"] = SettingInt(settings?["mixedPlaylist"], 0).ToString(),
                ["streamingType"] = SettingInt(settings?["streamingType"], 4).ToString(),
                ["serverLocation"] = SettingInt(settings?["serverLocation"], 1).ToString(),
            }, tok);
            if (c2 != 200) return false;

            p["device_id"] = id;
            Write(o);
            return true;
        }
        catch { return false; }
    }
}

// OkHttp 4.12 на 127.0.0.1:19079. Если процесса нет, запросы остаются на штатном клиенте.
static class KpItemStore
{
    static readonly object kpItemLock = new();
    static string Key(long id) => "kp_item:" + id;

    public static JObject Get(long id)
    {
        if (id <= 0) return null;
        try
        {
            string raw = HomeDb.Get(Key(id));
            return string.IsNullOrEmpty(raw) ? null : JObject.Parse(raw);
        }
        catch { return null; }
    }

    public static void Remember(string body)
    {
        try
        {
            var item = JObject.Parse(body)["item"] as JObject;
            long id = (long?)item?["id"] ?? 0;
            if (id <= 0 || item == null) return;
            // Сезоны, серии, качество файлов и адреса. Без этого карточка снова открывала бы браузер.
            HomeDb.Set(Key(id), item.ToString(Formatting.None));
        }
        catch { }
    }

    public static void RememberCaptureItem(JObject item, bool fromPlay = false)
    {
        try
        {
            long id = (long?)item?["id"] ?? 0;
            if (id <= 0 || item == null) return;
            lock (kpItemLock)
            {
                var existing = Get(id);
                var merged = (JObject)item.DeepClone();
                if (fromPlay)
                {
                    if ((int?)merged["max_height"] > 0) merged["quality_source"] = "play";
                    if (merged["voices"] is JArray mv && mv.Count > 0)
                    {
                        merged["voices_source"] = "play";
                        merged["voices_state"] = "ready";
                    }
                }
                if (merged["seasons"] is JArray newSeasons)
                {
                    long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var existingByNum = existing?["seasons"] is JArray exSeasons
                        ? exSeasons.Children<JObject>().Where(s => (int?)s["number"] > 0)
                            .GroupBy(s => (int)s["number"]).ToDictionary(g => g.Key, g => g.First())
                        : new Dictionary<int, JObject>();
                    foreach (var ns in newSeasons.Children<JObject>())
                    {
                        int sn = (int?)ns["number"] ?? 0;
                        bool emptyStub = (ns["episodes"] is not JArray ne || ne.Count == 0) && (int?)ns["first_episode"] == 1;
                        if (emptyStub && sn > 0 && existingByNum.TryGetValue(sn, out var ex)
                            && ex["episodes"] is JArray exEps && exEps.Count > 0)
                        {
                            ns["episodes"] = exEps.DeepClone();
                            if (ex["kp_scanned_at"] != null) ns["kp_scanned_at"] = ex["kp_scanned_at"].DeepClone();
                            ns.Remove("first_episode");
                        }
                        else if (ns["episodes"] is JArray eps && eps.Count > 0 && ns["kp_scanned_at"] == null)
                        {
                            ns["kp_scanned_at"] = nowSec;
                        }
                    }
                }
                if (existing != null)
                {
                    if ((string)existing["quality_source"] == "play" && (int?)existing["max_height"] > 0
                        && (string)merged["quality_source"] != "play")
                    {
                        merged["max_height"] = existing["max_height"];
                        merged["quality_source"] = "play";
                    }
                    if ((string)existing["voices_source"] == "play" && existing["voices"] is JArray ev && ev.Count > 0
                        && (string)merged["voices_source"] != "play")
                    {
                        merged["voices"] = ev.DeepClone();
                        merged["voices_source"] = "play";
                        merged["voices_state"] = "ready";
                    }
                }
                merged["kp_updated_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                HomeDb.Set(Key(id), merged.ToString(Formatting.None));
                HomeDb.RecordSyncEntity("item:" + id);
            }
        }
        catch { }
    }

    public static void RememberCapturePlayback(long id, JArray voices, int maxHeight)
    {
        if (id <= 0) return;
        try
        {
            lock (kpItemLock)
            {
                var existing = Get(id) ?? new JObject { ["id"] = id };
                bool changed = false;
                if (voices != null && voices.Count > 0)
                {
                    existing["voices"] = voices.DeepClone();
                    existing["voices_source"] = "play";
                    existing["voices_state"] = "ready";
                    changed = true;
                }
                if (maxHeight is 480 or 720 or 1080 or 2160)
                {
                    existing["max_height"] = maxHeight;
                    existing["quality_source"] = "play";
                    changed = true;
                }
                if (changed)
                {
                    existing["kp_updated_at"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    HomeDb.Set(Key(id), existing.ToString(Formatting.None));
                    HomeDb.RecordSyncEntity("item:" + id);
                }
            }
        }
        catch { }
    }

    static readonly string[] SyncScalarFields = {
        "id", "type", "subtype", "title", "year", "cast", "plot", "overview",
        "directors", "countries", "genres", "posters", "duration", "imdb",
        "kinopoisk", "voices_source", "voices_state", "max_height",
        "quality_source", "capture_card", "kp_updated_at"
    };
    static readonly string[] SyncVoiceFields = { "id", "index", "lang", "name", "title", "type", "author" };

    public static List<string> ExportAllItemEntities()
    {
        var list = new List<string>();
        foreach (var kv in HomeDb.All())
        {
            if (!kv.Key.StartsWith("kp_item:", StringComparison.Ordinal)) continue;
            if (!long.TryParse(kv.Key.Substring(8), out long id) || id <= 0) continue;
            try
            {
                var j = JObject.Parse(kv.Value);
                if ((bool?)j["capture_card"] == true) list.Add("item:" + id);
            }
            catch { }
        }
        return list;
    }

    public static JObject ExportSyncedItem(long id)
    {
        var raw = Get(id);
        if (raw == null || (bool?)raw["capture_card"] != true) return null;
        var o = new JObject();
        foreach (var k in SyncScalarFields)
            if (raw[k] != null && raw[k].Type != JTokenType.Null) o[k] = raw[k].DeepClone();
        if (raw["voices"] is JArray vs)
        {
            var va = new JArray();
            foreach (var v in vs.Children<JObject>())
            {
                var cv = new JObject();
                foreach (var vk in SyncVoiceFields)
                    if (v[vk] != null && v[vk].Type != JTokenType.Null) cv[vk] = v[vk].DeepClone();
                if (cv.Count > 0) va.Add(cv);
            }
            o["voices"] = va;
        }
        if (raw["seasons"] is JArray ss)
        {
            var sa = new JArray();
            foreach (var s in ss.Children<JObject>())
            {
                int sn = (int?)s["number"] ?? 0;
                if (sn <= 0 || s["episodes"] is not JArray eps || eps.Count == 0) continue;
                var ea = new JArray();
                foreach (var ep in eps.Children<JObject>())
                {
                    int en = (int?)ep["number"] ?? 0;
                    if (en <= 0) continue;
                    var ce = new JObject { ["number"] = en };
                    if (!string.IsNullOrEmpty((string)ep["title"])) ce["title"] = (string)ep["title"];
                    if ((int?)ep["duration"] > 0) ce["duration"] = (int)ep["duration"];
                    ea.Add(ce);
                }
                if (ea.Count == 0) continue;
                var cs = new JObject { ["number"] = sn, ["episodes"] = ea };
                if ((long?)s["kp_scanned_at"] > 0) cs["kp_scanned_at"] = (long)s["kp_scanned_at"];
                sa.Add(cs);
            }
            o["seasons"] = sa;
        }
        return o;
    }

    static int SourcePrio(string src) => src == "play" ? 2 : (src == "catalog" ? 1 : 0);

    static string SyncVoiceKey(JObject v) =>
        v["id"] != null ? "id:" + v["id"] :
        v["index"] != null ? "idx:" + v["index"] :
        "nm:" + ((string)v["lang"] ?? "") + "|" + ((string)v["title"] ?? (string)v["name"] ?? "");

    public static void ImportSyncedItems(JArray items, out int applied)
    {
        applied = 0;
        if (items == null || items.Count == 0) return;
        int n = 0;
        lock (kpItemLock)
        {
            foreach (var raw in items.Children<JObject>())
            {
                if ((bool?)raw["capture_card"] != true) continue;
                long id = (long?)raw["id"] ?? 0;
                if (id is < 1 or > 999999999) continue;
                var inc = new JObject();
                foreach (var k in SyncScalarFields)
                    if (raw[k] != null && raw[k].Type != JTokenType.Null) inc[k] = raw[k].DeepClone();
                inc["id"] = id; inc["capture_card"] = true;
                if (raw["voices"] is JArray rvs) inc["voices"] = rvs.DeepClone();
                if (raw["seasons"] is JArray rss) inc["seasons"] = rss.DeepClone();

                var loc = Get(id);
                if (loc == null)
                {
                    HomeDb.Set(Key(id), inc.ToString(Formatting.None));
                    n++;
                    continue;
                }
                bool locSer = (string)loc["type"] == "serial", incSer = (string)inc["type"] == "serial";
                if (!string.IsNullOrEmpty((string)loc["type"]) && !string.IsNullOrEmpty((string)inc["type"]) && locSer != incSer) continue;

                var merged = (JObject)loc.DeepClone();
                bool changed = false;
                foreach (var k in new[] { "title", "year", "cast", "plot", "overview", "directors", "countries", "genres", "posters", "duration", "imdb", "kinopoisk", "subtype" })
                {
                    var cur = merged[k];
                    bool empty = cur == null || cur.Type == JTokenType.Null || (cur.Type == JTokenType.String && string.IsNullOrEmpty((string)cur)) || (cur is JArray a && a.Count == 0);
                    if (empty && inc[k] != null && inc[k].Type != JTokenType.Null) { merged[k] = inc[k].DeepClone(); changed = true; }
                }
                if (inc["seasons"] is JArray inSeasons)
                {
                    var bySn = new SortedDictionary<int, JObject>();
                    if (merged["seasons"] is JArray exSeasons)
                        foreach (var ls in exSeasons.Children<JObject>())
                        {
                            int sn = (int?)ls["number"] ?? 0;
                            if (sn > 0) bySn[sn] = ls;
                        }
                    foreach (var ns in inSeasons.Children<JObject>())
                    {
                        int sn = (int?)ns["number"] ?? 0;
                        if (sn <= 0 || ns["episodes"] is not JArray ne || ne.Count == 0) continue;
                        var inEps = new SortedDictionary<int, JObject>();
                        foreach (var ep in ne.Children<JObject>())
                        {
                            int en = (int?)ep["number"] ?? 0;
                            if (en > 0) inEps[en] = (JObject)ep.DeepClone();
                        }
                        if (inEps.Count == 0) continue;
                        if (!bySn.TryGetValue(sn, out var ls))
                        {
                            bySn[sn] = (JObject)ns.DeepClone();
                            changed = true;
                            continue;
                        }
                        var locEps = new SortedDictionary<int, JObject>();
                        if (ls["episodes"] is JArray le)
                            foreach (var ep in le.Children<JObject>())
                            {
                                int en = (int?)ep["number"] ?? 0;
                                if (en > 0) locEps[en] = (JObject)ep.DeepClone();
                            }
                        if (inEps.Count > locEps.Count)
                        {
                            foreach (var kv in locEps)
                                if (inEps.TryGetValue(kv.Key, out var ie) && string.IsNullOrEmpty((string)ie["title"]) && !string.IsNullOrEmpty((string)kv.Value["title"]))
                                    ie["title"] = kv.Value["title"];
                            ls["episodes"] = new JArray(inEps.Values);
                            if ((long?)ns["kp_scanned_at"] > ((long?)ls["kp_scanned_at"] ?? 0)) ls["kp_scanned_at"] = ns["kp_scanned_at"];
                            ls.Remove("first_episode");
                            changed = true;
                        }
                        else if (inEps.Count == locEps.Count)
                        {
                            bool epTtl = false;
                            foreach (var kv in inEps)
                                if (locEps.TryGetValue(kv.Key, out var ex) && string.IsNullOrEmpty((string)ex["title"]) && !string.IsNullOrEmpty((string)kv.Value["title"]))
                                {
                                    ex["title"] = kv.Value["title"];
                                    epTtl = true;
                                }
                            if (epTtl) { ls["episodes"] = new JArray(locEps.Values); changed = true; }
                        }
                    }
                    if (bySn.Count > 0) merged["seasons"] = new JArray(bySn.Values);
                }

                int lqp = SourcePrio((string)merged["quality_source"]), iqp = SourcePrio((string)inc["quality_source"]);
                int lqh = (int?)merged["max_height"] ?? 0, iqh = (int?)inc["max_height"] ?? 0;
                if (iqp > lqp || (iqp == lqp && iqh > lqh))
                {
                    merged["max_height"] = iqh;
                    if (!string.IsNullOrEmpty((string)inc["quality_source"])) merged["quality_source"] = inc["quality_source"];
                    changed = true;
                }

                var lvs = merged["voices"] as JArray ?? new JArray();
                var ivs = inc["voices"] as JArray ?? new JArray();
                int lvp = SourcePrio((string)merged["voices_source"]), ivp = SourcePrio((string)inc["voices_source"]);
                if (ivs.Count > 0 && ivp > lvp)
                {
                    merged["voices"] = ivs.DeepClone();
                    if (!string.IsNullOrEmpty((string)inc["voices_source"])) merged["voices_source"] = inc["voices_source"];
                    if (!string.IsNullOrEmpty((string)inc["voices_state"])) merged["voices_state"] = inc["voices_state"];
                    changed = true;
                }
                else if (ivs.Count > 0 && ivp == lvp)
                {
                    var vMap = new Dictionary<string, JObject>();
                    var combined = new JArray();
                    foreach (var v in lvs.Children<JObject>()) { string vk = SyncVoiceKey(v); vMap[vk] = (JObject)v.DeepClone(); combined.Add(vMap[vk]); }
                    bool vAdded = false;
                    foreach (var v in ivs.Children<JObject>())
                    {
                        string vk = SyncVoiceKey(v);
                        if (!vMap.ContainsKey(vk)) { vMap[vk] = (JObject)v.DeepClone(); combined.Add(vMap[vk]); vAdded = true; }
                    }
                    if (vAdded)
                    {
                        merged["voices"] = combined;
                        changed = true;
                    }
                }
                if (changed)
                {
                    if ((long?)inc["kp_updated_at"] > ((long?)merged["kp_updated_at"] ?? 0)) merged["kp_updated_at"] = inc["kp_updated_at"];
                    HomeDb.Set(Key(id), merged.ToString(Formatting.None));
                    n++;
                }
            }
        }
        applied = n;
    }

    // Кэш отстаёт от вышедших серий TMDB, и эту отметку TMDB мы ещё не спрашивали у Кинопаба.
    public static async Task<bool> BehindTmdb(JObject item, long kpId)
        => await CheckTmdbSeasons(item, kpId) == true;

    public static async Task<bool?> CheckTmdbSeasons(JObject item, long kpId)
    {
        if (item == null || kpId <= 0) return false;
        if (KpMap.MediaOf((string)item["type"]) != "tv" && item["seasons"] is not JArray) return false;
        var card = KpMap.CardForKp(kpId);
        if (card == null) return null;
        if (CardKind.Media(card) != "tv") return false;
        long tmdb = (long?)card["id"] ?? 0;
        var aired = KpUnified.AiredFromCard(card) ?? (tmdb > 0 ? await KpUnified.AiredCounts(tmdb) : null);
        if (aired == null || aired.Count == 0) return null;
        string sig = string.Join(",", aired.OrderBy(p => p.Key).Select(p => p.Key + ":" + p.Value));
        if (Covers(item, aired)) return false;
        return HomeDb.Get("kp_item_asked:" + kpId) != sig;
    }

    public static async Task MarkAsked(long kpId)
    {
        var card = KpMap.CardForKp(kpId);
        if (card == null || CardKind.Media(card) != "tv") return;
        long tmdb = (long?)card["id"] ?? 0;
        var aired = KpUnified.AiredFromCard(card) ?? (tmdb > 0 ? await KpUnified.AiredCounts(tmdb) : null);
        if (aired == null || aired.Count == 0) return;
        string sig = string.Join(",", aired.OrderBy(p => p.Key).Select(p => p.Key + ":" + p.Value));
        HomeDb.Set("kp_item_asked:" + kpId, sig);
    }

    public static int FirstBehindSeason(JObject item, Dictionary<int, int> aired)
    {
        if (aired == null || aired.Count == 0) return 0;
        var seasons = aired.Keys.Where(k => k > 0 && aired[k] > 0).OrderByDescending(k => k).ToList();
        if (seasons.Count == 0) return 0;
        if (item == null) return seasons[0];
        bool isCapture = (bool?)item["capture_card"] == true;
        foreach (int sn in seasons)
            if (!CoversSeason(item, sn, aired[sn], isCapture)) return sn;
        return 0;
    }

    public static bool Covers(JObject item, Dictionary<int, int> aired)
    {
        if (item == null || item["seasons"] is not JArray seasons) return false;
        bool isCapture = (bool?)item["capture_card"] == true;
        foreach (var pair in aired)
        {
            if (pair.Key <= 0 || pair.Value <= 0) continue;
            if (!CoversSeason(item, pair.Key, pair.Value, isCapture)) return false;
        }
        return true;
    }

    public static bool CoversSeason(JObject item, int seasonNum, int airedCount)
        => item != null && CoversSeason(item, seasonNum, airedCount, (bool?)item["capture_card"] == true);

    static bool CoversSeason(JObject item, int seasonNum, int airedCount, bool isCapture)
    {
        if (airedCount <= 0) return true;
        if (item["seasons"] is not JArray seasons) return false;
        var season = seasons.Children<JObject>().FirstOrDefault(s => (int?)s["number"] == seasonNum);
        if (season?["episodes"] is not JArray episodes) return false;
        int have = episodes.Count(e =>
        {
            int n = (int?)e["number"] ?? 0;
            return n > 0 && n <= airedCount && (isCapture || (e["files"] is JArray files && files.Count > 0));
        });
        return have >= airedCount;
    }

    public static HashSet<(int s, int e)> EpisodeSet(long kpId)
    {
        var res = new HashSet<(int s, int e)>();
        var item = Get(kpId);
        if (item?["seasons"] is not JArray seasons) return res;
        bool isCapture = (bool?)item["capture_card"] == true;
        foreach (var se in seasons.Children<JObject>())
        {
            int sn = (int?)se["number"] ?? 0;
            if (sn <= 0 || se["episodes"] is not JArray eps) continue;
            foreach (var ep in eps.Children<JObject>())
            {
                int en = (int?)ep["number"] ?? 0;
                if (en <= 0) continue;
                if (isCapture || (ep["files"] is JArray files && files.Count > 0))
                    res.Add((sn, en));
            }
        }
        return res;
    }
}

static class KpBrowser
{
    static readonly HttpClient http = new(new HttpClientHandler
        { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        { Timeout = TimeSpan.FromSeconds(120) };
    static string CapturePilot => Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_PILOT")?.Trim().TrimEnd('/');
    internal static string CaptureSessionKey => Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_SESSION_KEY");
    internal static Task<HttpResponseMessage> SendCaptureSession(HttpRequestMessage request, CancellationToken cancellation = default)
    {
        request.Headers.ConnectionClose = true;
        return http.SendAsync(request, cancellation);
    }
    static string ConfiguredCatalogWorker => Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_CATALOG_WORKER")?.Trim().TrimEnd('/');
    static string CaptureCatalogWorker => ConfiguredCatalogWorker ?? CapturePilot;
    static readonly Dictionary<string, string> captureWorkers = LoadCaptureWorkers();
    public static bool CaptureEnabled => captureWorkers != null || !string.IsNullOrEmpty(CapturePilot);
    internal static bool ManagedCapture => captureWorkers != null;
    static string CaptureCardSetting => Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_CARD")?.Trim();
    public static bool CaptureCardMode => CaptureEnabled && !string.IsNullOrEmpty(CaptureCardSetting);
    public static bool CaptureCatalog => CaptureCardMode && Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_CATALOG") == "1";
    public static bool CaptureMappedCatalog => ManagedCapture && !CaptureCardMode
        && Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_MAPPED_CATALOG") == "1";
    internal static bool CaptureCatalogueSignIn => CaptureMappedCatalog
        && Uri.TryCreate(ConfiguredCatalogWorker, UriKind.Absolute, out var worker)
        && (worker.Scheme == "http" || worker.Scheme == "https") && worker.AbsolutePath == "/"
        && worker.UserInfo.Length == 0 && worker.Query.Length == 0 && worker.Fragment.Length == 0
        && !captureWorkers.Values.Contains(worker.GetLeftPart(UriPartial.Authority), StringComparer.OrdinalIgnoreCase)
        && CaptureSessionKey?.Length >= 32;

    internal static async Task<HttpResponseMessage> CaptureCatalogueSession(JObject data, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ConfiguredCatalogWorker + "/v1/session");
        request.Headers.ConnectionClose = true;
        request.Headers.Add("X-Kp-Session-Key", CaptureSessionKey);
        request.Content = new StringContent(data.ToString(Formatting.None), Encoding.UTF8, "application/json");
        return await http.SendAsync(request, cancellation);
    }
    static readonly string CaptureEpisodeSetting = Environment.GetEnvironmentVariable("HOME_KP_CHROME_EPISODES")?.Trim() ?? "";
    public static bool CaptureSeries => CaptureCatalog
        ? Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_CATALOG_KIND") == "tv"
        : CaptureEpisodeSetting.Length != 0;
    public static readonly (int Season, int Episode)[] CaptureEpisodes = CaptureEpisodeSetting.Split(',')
        .Select(s => Regex.Match(s, @"\As([1-9][0-9]{0,2})e([1-9][0-9]{0,3})\z"))
        .Where(m => m.Success).Select(m => (Season: int.Parse(m.Groups[1].Value), Episode: int.Parse(m.Groups[2].Value)))
        .Where(x => x.Season <= 400 && x.Episode <= 5000).Distinct().OrderBy(x => x.Season).ThenBy(x => x.Episode).ToArray();
    public static bool CaptureAllowsEpisode(bool serial, int season, int episode)
        => CaptureSeries ? serial && (CaptureCatalog
            ? season is >= 1 and <= 400 && episode is >= 1 and <= 5000
            : CaptureEpisodes.Contains((season, episode))) : !serial && season == 0 && episode == 1;
    public static (long Tmdb, long KinoPub)? CaptureCard
    {
        get
        {
            if (!CaptureCardMode) return null;
            var pair = CaptureCardSetting.Split(':');
            if (pair.Length != 2 || !Regex.IsMatch(pair[0], @"\A[1-9][0-9]{0,11}\z")
                || !Regex.IsMatch(pair[1], @"\A[1-9][0-9]{0,8}\z")) return null;
            return (long.Parse(pair[0]), long.Parse(pair[1]));
        }
    }
    static string CatalogAccount(string profile)
        => profile == "uhd" || profile == "uhd_sdr" || profile == "4k" ? "uhd" : "main";

    static Dictionary<string, string> LoadCaptureWorkers()
    {
        string setting = Environment.GetEnvironmentVariable("HOME_KP_CAPTURE_DEVICE_ROUTES");
        if (string.IsNullOrWhiteSpace(setting)) return null;
        var routes = new Dictionary<string, string>(StringComparer.Ordinal);
        var origins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var config = JObject.Parse(setting, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            foreach (var binding in config.Properties())
            {
                if (!DeviceStore.ValidId(binding.Name) || binding.Value.Type != JTokenType.String
                    || !Uri.TryCreate(((string)binding.Value).Trim(), UriKind.Absolute, out var uri)
                    || (uri.Scheme != "http" && uri.Scheme != "https")
                    || uri.AbsolutePath != "/" || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
                    || !origins.Add(uri.GetLeftPart(UriPartial.Authority)))
                    return new Dictionary<string, string>();
                routes.Add(binding.Name, uri.GetLeftPart(UriPartial.Authority));
            }
        }
        catch (JsonException) { return new Dictionary<string, string>(); }
        return routes;
    }

    internal static IEnumerable<string> CaptureSlots()
    {
        if (captureWorkers == null || HomeDb.SandboxId != null) return Array.Empty<string>();
        foreach (var slot in captureWorkers.Keys) KpChromeBindings.Seed(slot, slot);
        return captureWorkers.Keys;
    }

    internal static KpChromeBindings.Binding CaptureBinding(string device)
    {
        CaptureSlots();
        return HomeDb.SandboxId == null ? KpChromeBindings.ForDevice(device) : null;
    }

    internal static string CaptureWorker(KpChromeBindings.Binding binding)
        => captureWorkers == null
            ? (string.IsNullOrEmpty(CapturePilot) ? null : CapturePilot)
            : binding == null ? null : captureWorkers.GetValueOrDefault(binding.Slot);

    internal const long CaptureFreshMs = 900_000;

    internal static string CaptureState(KpChromeBindings.Binding binding)
        => binding == null ? "unassigned"
            : binding.Status == "active" && HomeDb.Now() - binding.Observed >= CaptureFreshMs ? "unknown"
            : binding.Status == "unavailable" && HomeDb.Now() - binding.Observed >= 60_000 ? "unknown"
            : binding.Status;

    internal enum CatalogSlotPolicy { Default, PreferSecondary, SecondaryOnly }
    internal static readonly AsyncLocal<CatalogSlotPolicy> SlotPolicy = new();
    static readonly AsyncLocal<Action<string>> onSlotChosen = new();

    internal static bool IsPrimarySlot(string slot)
        => !string.IsNullOrEmpty(slot)
            && (slot.Equals("lampa_real_shield", StringComparison.OrdinalIgnoreCase)
                // fallback для переименованного слота основного ТВ
                || slot.Contains("shield", StringComparison.OrdinalIgnoreCase));

    internal static IDisposable EnterSlotObserver(Action<string> cb)
    {
        var prev = onSlotChosen.Value;
        onSlotChosen.Value = cb;
        return new SlotObserverReset(prev);
    }
    sealed class SlotObserverReset : IDisposable
    {
        readonly Action<string> prev;
        public SlotObserverReset(Action<string> prev) => this.prev = prev;
        public void Dispose() => onSlotChosen.Value = prev;
    }

    static readonly ConcurrentDictionary<string, (string Slot, DateTime At)> catalogJobSlots = new();

    internal static bool IsSlotUsable(KpChromeBindings.Binding b)
        => b != null && b.Observed > 0 && b.Status == "active"
            && (!b.SubscriptionDays.HasValue || b.SubscriptionDays.Value > 0);

    internal static bool HasAnyUsableSlot()
        => captureWorkers != null && captureWorkers.Keys.Any(slot => IsSlotUsable(KpChromeBindings.Read(slot)));

    internal static bool HasFreeCatalogSlot(CatalogSlotPolicy policy)
    {
        if (captureWorkers == null || captureWorkers.Count == 0) return false;
        CaptureSlots();
        var (busySlots, movingSlots) = KinoPubController.SnapshotCatalogSlotActivity();
        foreach (var kv in captureWorkers)
        {
            string slot = kv.Key;
            if (policy == CatalogSlotPolicy.SecondaryOnly && IsPrimarySlot(slot)) continue;
            if (busySlots.Contains(slot) || movingSlots.Contains(slot)) continue;
            if (!IsSlotUsable(KpChromeBindings.Read(slot))) continue;
            return true;
        }
        return false;
    }

    internal static List<(string Slot, string Url, bool BusyFallback)> SelectCatalogWorkers(
        string requestingDevice, string jobKey, bool poll, bool allowBusyCacheFallback)
    {
        if (captureWorkers == null || captureWorkers.Count == 0)
            return new List<(string, string, bool)>();
        CaptureSlots();
        var policy = SlotPolicy.Value;
        string ownSlot = !string.IsNullOrEmpty(requestingDevice) && DeviceStore.ValidId(requestingDevice)
            ? KpChromeBindings.ForDevice(requestingDevice)?.Slot
            : null;
        var (busySlots, movingSlots) = KinoPubController.SnapshotCatalogSlotActivity();
        var free = new List<(string Slot, string Url, int OwnRank, int SecondaryRank, int StateRank)>();
        var busyActive = new List<(string Slot, string Url)>();
        foreach (var kv in captureWorkers)
        {
            string slot = kv.Key;
            string url = kv.Value;
            if (policy == CatalogSlotPolicy.SecondaryOnly && IsPrimarySlot(slot)) continue;
            if (movingSlots.Contains(slot)) continue;
            var binding = KpChromeBindings.Read(slot);
            if (!IsSlotUsable(binding)) continue;
            string state = CaptureState(binding);
            if (busySlots.Contains(slot))
            {
                if (allowBusyCacheFallback) busyActive.Add((slot, url));
                continue;
            }
            int ownRank = (ownSlot != null && slot == ownSlot) ? 0 : 1;
            int secRank = policy == CatalogSlotPolicy.Default
                ? 0
                : (IsPrimarySlot(slot) ? 2 : (slot.StartsWith("slot_", StringComparison.OrdinalIgnoreCase) ? 0 : 1));
            int stateRank = state == "active" ? 0 : 1;
            free.Add((slot, url, ownRank, secRank, stateRank));
        }
        var ordered = free
            .OrderBy(x => x.OwnRank)
            .ThenBy(x => x.SecondaryRank)
            .ThenBy(x => x.StateRank)
            .ThenBy(x => x.Slot, StringComparer.Ordinal)
            .Select(x => (x.Slot, x.Url, BusyFallback: false))
            .ToList();
        if (poll && !string.IsNullOrEmpty(jobKey)
            && catalogJobSlots.TryGetValue(jobKey, out var sticky)
            && DateTime.UtcNow - sticky.At < TimeSpan.FromSeconds(60))
        {
            int idx = ordered.FindIndex(x => x.Slot == sticky.Slot);
            if (idx > 0)
            {
                var item = ordered[idx];
                ordered.RemoveAt(idx);
                ordered.Insert(0, item);
            }
        }
        if (ordered.Count == 0 && allowBusyCacheFallback && busyActive.Count > 0)
        {
            var firstBusy = busyActive[0];
            ordered.Add((firstBusy.Slot, firstBusy.Url, BusyFallback: true));
        }
        return ordered;
    }

    static async Task<(int code, JObject body)> CallSharedCatalog(
        string path, JObject payload, string jobKey, bool poll, bool allowBusyCacheFallback, CancellationToken cancellation)
    {
        string reqDevice = Profiles.Current?.Device;
        string stickySlot = poll && !string.IsNullOrEmpty(jobKey)
            && catalogJobSlots.TryGetValue(jobKey, out var sticky)
            && DateTime.UtcNow - sticky.At < TimeSpan.FromSeconds(60)
            ? sticky.Slot
            : null;
        var candidates = SelectCatalogWorkers(reqDevice, jobKey, poll, allowBusyCacheFallback);
        if (candidates.Count == 0)
            return (503, new JObject { ["error"] = "catalog_all_slots_busy" });
        bool sawBusy = false;
        foreach (var (slot, url, busyFallback) in candidates)
        {
            try
            {
                JObject callPayload = payload;
                if (poll && slot != stickySlot && payload.ContainsKey("poll"))
                {
                    callPayload = (JObject)payload.DeepClone();
                    callPayload["poll"] = false;
                }
                var (code, body) = await CallCaptureCatalog(url, path, callPayload, cancellation);
                if (code == 409)
                {
                    string err = (string)body?["error"];
                    if (err is "slot_busy_playback" or "chrome_busy" or "chrome_profile_busy")
                    {
                        sawBusy = true;
                        if (!string.IsNullOrEmpty(jobKey)) catalogJobSlots.TryRemove(jobKey, out _);
                        continue;
                    }
                }
                if (code >= 502)
                {
                    if (!string.IsNullOrEmpty(jobKey)) catalogJobSlots.TryRemove(jobKey, out _);
                    continue;
                }
                if (!busyFallback && !string.IsNullOrEmpty(jobKey) && (code == 200 || code == 202))
                    catalogJobSlots[jobKey] = (slot, DateTime.UtcNow);
                onSlotChosen.Value?.Invoke(slot);
                return (code, body);
            }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
            {
                if (!string.IsNullOrEmpty(jobKey)) catalogJobSlots.TryRemove(jobKey, out _);
                if (cancellation.IsCancellationRequested) throw;
            }
        }
        return sawBusy
            ? (503, new JObject { ["error"] = "catalog_all_slots_busy" })
            : (502, new JObject { ["error"] = "browser_unavailable" });
    }

    public static async Task<(int code, JObject body)> ReadCaptureCatalog(long item, bool serial, string title, int season, CancellationToken cancellation)
    {
        var payload = new JObject { ["item"] = item, ["serial"] = serial, ["title"] = title ?? "", ["season"] = season };
        if (CaptureMappedCatalog && string.IsNullOrEmpty(ConfiguredCatalogWorker) && ManagedCapture)
            return await CallSharedCatalog("/v1/catalog", payload, $"read:{item}:{(serial ? 1 : 0)}:{season}", poll: false, allowBusyCacheFallback: true, cancellation);
        string worker = CaptureMappedCatalog ? ConfiguredCatalogWorker : CaptureCatalogWorker;
        return await CallCaptureCatalog(worker, "/v1/catalog", payload, cancellation);
    }

    public static Task<(int code, JObject body)> SearchCaptureCatalog(long tmdb, bool serial, string title, int year, bool poll, CancellationToken cancellation)
    {
        var payload = new JObject { ["tmdb"] = tmdb, ["serial"] = serial, ["title"] = title, ["year"] = year, ["poll"] = poll };
        if (string.IsNullOrEmpty(ConfiguredCatalogWorker) && ManagedCapture)
            return CallSharedCatalog("/v1/catalog/search", payload, $"search:{tmdb}:{(serial ? 1 : 0)}", poll: poll, allowBusyCacheFallback: false, cancellation);
        return CallCaptureCatalog(ConfiguredCatalogWorker, "/v1/catalog/search", payload, cancellation);
    }

    static async Task<(int code, JObject body)> CallCaptureCatalog(string worker, string path, JObject payload, CancellationToken cancellation)
    {
        if (string.IsNullOrEmpty(worker))
            return (503, new JObject { ["error"] = "chrome_catalog_unavailable" });
        using var request = new HttpRequestMessage(HttpMethod.Post, worker + path);
        request.Headers.ConnectionClose = true;
        if (!string.IsNullOrEmpty(CaptureSessionKey))
            request.Headers.Add("X-Kp-Session-Key", CaptureSessionKey);
        request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        using var response = await http.SendAsync(request, deadline.Token);
        string body = await response.Content.ReadAsStringAsync(deadline.Token);
        return ((int)response.StatusCode, JObject.Parse(body));
    }

    public static string CatalogDevice(string profile, HttpMethod method, string url)
    {
        string account = CatalogAccount(profile);
        string device = Profiles.Current?.Device;
        if (method != HttpMethod.Get || !DeviceStore.ValidId(device) || device.StartsWith("web_", StringComparison.Ordinal)
            || !Regex.IsMatch(new Uri(url).AbsolutePath, @"^/v1/(?:items|genres|types|countries)(?:/|$)"))
            return account;
        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(device));
        return "d_" + Convert.ToHexString(digest.AsSpan(0, 12)).ToLowerInvariant();
    }

    public static string PlaybackDevice(string device)
        => "p_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(device)).AsSpan(0, 12)).ToLowerInvariant();

    public static Task<HttpResponseMessage> Playback(string worker, JObject body, CancellationToken cancellation)
    {
        var content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
        return SendPlayback(worker, content, cancellation);
    }

    static async Task<HttpResponseMessage> SendPlayback(string playbackBase, HttpContent content, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, playbackBase + "/v1/playback") { Content = content };
        request.Headers.ConnectionClose = true;
        if (!string.IsNullOrEmpty(CaptureSessionKey))
            request.Headers.Add("X-Kp-Session-Key", CaptureSessionKey);
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
    }

    public static string PlaybackAccount(string profile) => CatalogAccount(profile);
}

public class KinoPubController : BaseController
{
    static readonly string[] AllowedApi =
    {
        "items", "genres", "types", "user", "collections", "countries", "tv", "playlists"
    };

    static ActionResult Json(object o, int code = 200) => new ContentResult
    {
        Content = o is string s ? s : JsonConvert.SerializeObject(o),
        ContentType = "application/json; charset=utf-8",
        StatusCode = code
    };

    // Профиль клиента: заголовок X-KP-Profile или параметр ?profile=
    string Prof(bool strict = false)
    {
        string v = Request.Headers["X-KP-Profile"].FirstOrDefault();
        if (string.IsNullOrEmpty(v)) v = Request.Query["profile"].FirstOrDefault();
        return KpStore.ResolveProfile(v, fallback: !strict);
    }

    [HttpGet, AllowAnonymous]
    [Route("kinopub.js")]
    public ActionResult Plugin()
    {
        string dir = string.IsNullOrEmpty(ModInit.modpath) ? "/opt/lampac/mods/HomeMedia" : ModInit.modpath;
        string js = System.IO.File.ReadAllText(Path.Combine(dir, "kinopub.js")).Replace("{localhost}", host);
        return ContentTo(js, "application/javascript; charset=utf-8");
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/profiles")]
    public ActionResult Profiles()
    {
        var cfg = KpStore.Load();
        var list = ((JObject)cfg["profiles"]).Properties().Select(pr => new
        {
            id = pr.Name,
            label = (string)pr.Value["label"],
            authorized = KpStore.HasToken(pr.Name),
            device = (string)pr.Value["device_title"],
            model = (string)pr.Value["device_model"],
            release = (string)pr.Value["device_release"],
            bound = (string)pr.Value["device_bound"]
        });
        var models = KpStore.BoxesPublic().Select(b => new { id = b.Model, label = b.Marketing + " · Android " + b.Release });
        return Json(new { profiles = list, models });
    }

    // Приставка сообщает свои Build.MODEL, выпуск и ANDROID_ID и закрепляет профиль за собой.
    [HttpGet, HttpPost, AllowAnonymous]
    [Route("kp/device/adopt")]
    public ActionResult AdoptDevice(string profile = null, string dev = null, string model = null, string release = null, string android_id = null, string build = null)
    {
        if (KpBrowser.ManagedCapture) return ChromeSessionRequired();
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        if (!DeviceStore.ValidId(dev)) return Json(new { error = "bad_dev" }, 400);
        profile = string.IsNullOrEmpty(profile) ? Prof(strict: true) : profile;
        if (!KpStore.Adopt(profile, dev, model, release, android_id, build))
            return Json(new { error = "locked" }, 409);
        return Json(new { ok = true, profile, dev });
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/account")]
    public ActionResult Account()
        => Guard.Ok(Request) ? RetiredAccount() : Json(new { error = "forbidden" }, 403);

    [HttpPost, AllowAnonymous, Route("kp/account"), Route("kp/account/browser/manage")]
    public ActionResult AccountSave()
        => Guard.Ok(Request) ? RetiredAccount() : Json(new { error = "forbidden" }, 403);

    ActionResult RetiredAccount()
        => KpBrowser.CaptureEnabled ? ChromeSessionRequired() : LegacyPlayback();
    ActionResult ChromeSessionRequired()
        => Json(new { error = "managed_chrome_session" }, 409);

    ActionResult CurrentChromeSession()
    {
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
        if (owner.Child) return Json(new { error = "profile_forbidden" }, 403);
        var binding = KpBrowser.CaptureBinding(owner.Device);
        string state = KpBrowser.CaptureState(binding);
        return Json(new { authorized = state == "active", state, assigned = binding != null,
            revision = binding?.Revision, max_height = binding?.MaxHeight ?? 0, sign_in = KpBrowser.CaptureSessionKey?.Length >= 32,
            can_recover = HasChromeCredentials(binding),
            profile = Prof(strict: true), capture_card = KpBrowser.CaptureCard != null });
    }

    [HttpGet, AllowAnonymous, Route("kp/chrome/session")]
    public ActionResult ChromeSession()
        => KpBrowser.ManagedCapture ? CurrentChromeSession() : StatusCode(404);

    public sealed class ChromeSignInRequest
    {
        public string Slot { get; set; }
        public long Revision { get; set; }
        public string Action { get; set; }
        public string Login { get; set; }
        public string Password { get; set; }
        public string Challenge { get; set; }
        public string Code { get; set; }
        public int? MaxHeight { get; set; }
        public bool ApplyNow { get; set; }
        public bool Remember { get; set; }
        public bool? AutoMode { get; set; }
    }

    [HttpGet, AllowAnonymous, Route("kp/chrome/catalogue/session")]
    public Task<ActionResult> CatalogueChromeStatus() => CatalogueChromeSession(new ChromeSignInRequest { Action = "status" });

    [HttpPost, AllowAnonymous, Route("kp/chrome/catalogue/session")]
    public async Task<ActionResult> CatalogueChromeSession([FromBody] ChromeSignInRequest input)
    {
        if (!KpBrowser.CaptureCatalogueSignIn || HomeDb.SandboxId != null) return StatusCode(404);
        var owner = HomeMedia.Profiles.Current;
        if (owner?.Admin != true || !Guard.AdminWrite(Request, HttpContext))
            return Json(new { error = "admin_required" }, 403);
        if (input?.Action is not ("status" or "pending" or "start" or "code" or "cancel")
            || (HttpMethods.IsPost(Request.Method) && input.Action == "status")
            || (input.Action == "start" && (input.Login?.Trim().Length is not (>= 1 and <= 256)
                || input.Password?.Length is not (>= 1 and <= 256)))
            || ((input.Action is "code" or "cancel") && !Regex.IsMatch(input.Challenge ?? "", @"\A[0-9a-f]{48}\z"))
            || (input.Action == "code" && !Regex.IsMatch(input.Code ?? "", @"\A[0-9]{6}\z")))
            return Json(new { error = "bad_request" }, 400);
        var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"catalogue\n{owner.Id}\n{owner.Device}"))).ToLowerInvariant();
        var data = new JObject { ["action"] = input.Action, ["owner"] = scope, ["scope"] = "catalogue" };
        if (input.Action == "start")
        {
            data["login"] = input.Login.Trim();
            data["password"] = input.Password;
        }
        else if (input.Action is "code" or "cancel")
        {
            data["challenge"] = input.Challenge;
            if (input.Action == "code") data["code"] = input.Code;
        }
        try
        {
            using var response = await KpBrowser.CaptureCatalogueSession(data, HttpContext.RequestAborted);
            var answer = JObject.Parse(await response.Content.ReadAsStringAsync(HttpContext.RequestAborted));
            answer.Remove("submitted");
            answer.Remove("subscription_days");
            return Json(answer, (int)response.StatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return Json(new { error = "browser_unavailable" }, 502);
        }
    }

    sealed record PendingChromeCredentials(string Scope, string Challenge, string Ciphertext, long Until);
    static readonly ConcurrentDictionary<string, PendingChromeCredentials> pendingChromeCredentials = new();

    internal static bool HasChromeCredentials(KpChromeBindings.Binding binding)
    {
        if (binding?.Device == null) return false;
        string secret = KpBrowser.CaptureSessionKey;
        if (secret == null || secret.Length < 32) return false;
        return KpImapAutoLogin.HasSharedCredentials(secret) || KpChromeBindings.ReadCredentials(binding.Device) != null;
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/session")]
    public async Task<ActionResult> ChromeSignIn([FromBody] ChromeSignInRequest input)
    {
        if (!KpBrowser.ManagedCapture || HomeDb.SandboxId != null) return StatusCode(404);
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        var owner = HomeMedia.Profiles.Current;
        if (input?.Slot != null)
        {
            if (owner?.Admin != true || !Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        }
        else
        {
            if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
            if (owner.Child) return Json(new { error = "profile_forbidden" }, 403);
        }
        Response.Headers["Cache-Control"] = "no-store";
        string secret = KpBrowser.CaptureSessionKey;
        if (input == null || input.Revision < 1 || input.Action is not ("start" or "code" or "cancel" or "reset" or "pending" or "quality" or "recover" or "forget_credentials" or "set_mode")
            || (input.Action == "quality" && input.MaxHeight is not (0 or 1080 or 2160))
            || (input.Action == "set_mode" && input.AutoMode == null)
            || (input.Action == "start" && (input.Login?.Trim().Length is not (>= 1 and <= 256)
                || input.Password?.Length is not (>= 1 and <= 256)))
            || ((input.Action is "code" or "cancel") && !Regex.IsMatch(input.Challenge ?? "", @"\A[0-9a-f]{48}\z"))
            || (input.Action == "code" && !Regex.IsMatch(input.Code ?? "", @"\A[0-9]{6}\z")))
            return Json(new { error = "bad_request" }, 400);
        if (input.Action == "set_mode" && (input.Slot == null || owner?.Admin != true || !Guard.AdminWrite(Request, HttpContext)))
            return Json(new { error = "admin_required" }, 403);
        bool apply4k = input.Action == "quality" && input.MaxHeight == 2160 && input.ApplyNow;
        if ((apply4k || input.Action is not ("quality" or "forget_credentials" or "set_mode")) && (secret == null || secret.Length < 32))
            return Json(new { error = "chrome_session_unavailable" }, 503);

        bool enteredGate = false;
        if (apply4k || input.Action is "start" or "recover")
        {
            if (!KpImapAutoLogin.TryEnterManualGate(out var gateError))
                return Json(new { error = gateError }, 409);
            enteredGate = true;
        }
        KpChromeBindings.Binding binding;
        string worker;
        PlaybackSession[] revoked;
        lock (playbackLock)
        {
            binding = input.Slot == null ? KpBrowser.CaptureBinding(owner.Device)
                : KpBrowser.CaptureSlots().Contains(input.Slot) ? KpChromeBindings.Read(input.Slot) : null;
            worker = KpBrowser.CaptureWorker(binding);
            if (binding?.Device == null || worker == null)
            {
                if (enteredGate) KpImapAutoLogin.LeaveManualGate();
                return Json(new { error = "chrome_slot_unassigned" }, 409);
            }
            if (binding.Revision != input.Revision)
            {
                if (enteredGate) KpImapAutoLogin.LeaveManualGate();
                return Json(new { error = "binding_conflict" }, 409);
            }
            if (input.Action == "forget_credentials")
            {
                if (movingSlots.Contains(binding.Slot)) return Json(new { error = "chrome_busy" }, 409);
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
                KpChromeBindings.ForgetCredentials(binding.Device);
                return Json(new { can_recover = false });
            }
            if (input.Action == "set_mode")
            {
                if (movingSlots.Contains(binding.Slot)) return Json(new { error = "chrome_busy" }, 409);
                if (!KpChromeBindings.SetAutoMode(binding, input.AutoMode.Value))
                    return Json(new { error = "binding_conflict" }, 409);
                return Json(new { auto_mode = input.AutoMode.Value });
            }
            if (input.Action == "quality" && !apply4k)
            {
                if (movingSlots.Contains(binding.Slot) || !KpChromeBindings.SetQuality(binding, input.MaxHeight.Value))
                    return Json(new { error = "binding_conflict" }, 409);
                return Json(new { max_height = input.MaxHeight.Value });
            }
            PrunePlayback();
            revoked = playbackSessions.Values.Where(p => p.Binding?.Slot == binding.Slot).ToArray();
            if (movingSlots.Contains(binding.Slot) || (input.Action != "reset" && revoked.Length != 0))
            {
                if (enteredGate) KpImapAutoLogin.LeaveManualGate();
                return Json(new { error = "chrome_busy" }, 409);
            }
            movingSlots.Add(binding.Slot);
            foreach (var session in revoked) session.Revoked = true;
        }
        KpImapAutoLogin.ManualImapSession imapSess = null;
        try
        {
            foreach (var session in revoked)
            {
                if (!await ClosePlayback(session)) return Json(new { error = "capture_stopping" }, 503);
                lock (playbackLock) playbackSessions.TryRemove(session.Ticket, out _);
            }
            var scope = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
                $"{binding.Slot}\n{binding.Device}\n{binding.Revision}"))).ToLowerInvariant();
            if (pendingChromeCredentials.TryGetValue(binding.Slot, out var expired) && expired.Until < HomeDb.Now())
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
            if (input.Action == "reset") pendingChromeCredentials.TryRemove(binding.Slot, out _);

            var data = new JObject { ["owner"] = scope, ["action"] = input.Action };
            if (input.Action is "start" or "recover" or "code")
            {
                if (input.Slot == null) data["prepare_4k"] = false;
                else if (binding.MaxHeight is 1080 or 2160) data["prepare_4k"] = binding.MaxHeight == 2160;
            }
            if (apply4k) data["action"] = "provision_4k";
            bool usedSharedCreds = false;
            if (input.Action == "start")
            {
                data["login"] = input.Login.Trim();
                data["password"] = input.Password;
            }
            else if (input.Action == "recover")
            {
                if (KpBrowser.CaptureState(binding) == "active")
                    return Json(new { error = "recovery_not_needed" }, 409);
                var (rLogin, rPass, isShared) = KpImapAutoLogin.ResolveSlotCredentials(secret, binding.Device);
                if (string.IsNullOrEmpty(rLogin) || string.IsNullOrEmpty(rPass))
                    return Json(new { error = "credentials_required" }, 409);
                usedSharedCreds = isShared;
                data["action"] = "start";
                data["login"] = rLogin;
                data["password"] = rPass;
            }
            else
            {
                data["challenge"] = input.Challenge;
                if (input.Action == "code") data["code"] = input.Code;
            }

            if (input.Action is "start" or "recover")
            {
                bool authFailed;
                (imapSess, authFailed) = await KpImapAutoLogin.TryOpenManualSessionAsync(binding.Slot, HttpContext.RequestAborted);
                if (authFailed) return Json(new { error = "imap_auth_failed" }, 502);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, worker + "/v1/session");
            request.Headers.Add("X-Kp-Session-Key", secret);
            request.Content = new StringContent(data.ToString(Formatting.None), Encoding.UTF8, "application/json");
            using var response = await KpBrowser.SendCaptureSession(request);
            var result = JObject.Parse(await response.Content.ReadAsStringAsync());
            string state = (string)result["state"];
            if (apply4k)
            {
                if (state == "login_required")
                {
                    KpChromeBindings.Observe(binding, state);
                    KpImapAutoLogin.TrySchedule(binding.Slot);
                }
                if (!response.IsSuccessStatusCode) return Json(result, (int)response.StatusCode);
                if ((string)result["quality_4k"] != "confirmed")
                    return Json(new { error = "chrome_4k_unconfirmed" }, 409);
                return KpChromeBindings.SetQuality(binding, 2160)
                    ? Json(new { max_height = 2160, quality_4k = "confirmed" })
                    : Json(new { error = "binding_conflict" }, 409);
            }
            if (input.Action == "cancel" && response.IsSuccessStatusCode)
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
            if (input.Action == "recover" && (string)result["error"] == "login_rejected")
            {
                if ((bool?)result["submitted"] == true)
                {
                    if (!usedSharedCreds)
                    {
                        KpChromeBindings.ForgetCredentials(binding.Device);
                        return Json(new { error = "credentials_required" }, 409);
                    }
                    KpImapAutoLogin.TripBreaker("login_rejected", binding.Slot, untilMs: 0);
                }
                return Json(result, (int)response.StatusCode);
            }

            if (imapSess != null && input.Action is "start" or "recover"
                && state == "code_required" && (bool?)result["submitted"] == true
                && (string)result["challenge"] is string autoChallenge)
            {
                int pollMs = input.Slot != null ? 65_000 : 22_000;
                var (imapCode, timedOut, ambiguous) = await KpImapAutoLogin.PollManualCodeAsync(
                    imapSess, pollMs, HttpContext.RequestAborted);
                if (HttpContext.RequestAborted.IsCancellationRequested)
                {
                    await KpImapAutoLogin.TryCancelWorkerAsync(worker, secret, scope, autoChallenge);
                    return StatusCode(499);
                }
                if (binding.AutoMode)
                {
                    if (ambiguous)
                    {
                        await KpImapAutoLogin.TryCancelWorkerAsync(worker, secret, scope, autoChallenge);
                        KpImapAutoLogin.TripBreaker("code_ambiguous", binding.Slot, untilMs: 0);
                        return Json(new { error = "code_ambiguous" }, 422);
                    }
                    if (imapCode != null)
                    {
                        var codePayload = new JObject
                        {
                            ["owner"] = scope,
                            ["action"] = "code",
                            ["challenge"] = autoChallenge,
                            ["code"] = imapCode,
                            ["prepare_4k"] = input.Slot != null && binding.MaxHeight == 2160
                        };
                        using var codeReq = new HttpRequestMessage(HttpMethod.Post, worker + "/v1/session");
                        codeReq.Headers.Add("X-Kp-Session-Key", secret);
                        codeReq.Content = new StringContent(codePayload.ToString(Formatting.None), Encoding.UTF8, "application/json");
                        HttpResponseMessage codeResp;
                        JObject codeResult;
                        try
                        {
                            codeResp = await KpBrowser.SendCaptureSession(codeReq, HttpContext.RequestAborted);
                            codeResult = JObject.Parse(await codeResp.Content.ReadAsStringAsync());
                        }
                        catch
                        {
                            await KpImapAutoLogin.TryCancelWorkerAsync(worker, secret, scope, autoChallenge);
                            return Json(new { error = "browser_unavailable" }, 502);
                        }
                        using (codeResp)
                        {
                            string cState = (string)codeResult["state"];
                            string cErr = (string)codeResult["error"];
                            if (codeResp.IsSuccessStatusCode && cState == "active")
                            {
                                if (input.Action == "start")
                                {
                                    pendingChromeCredentials.TryRemove(binding.Slot, out _);
                                    string enc = input.Remember
                                        ? KpChromeCredentials.Seal(secret, binding.Device, input.Login.Trim(), input.Password) : null;
                                    if (enc == null) KpChromeBindings.ForgetCredentials(binding.Device);
                                    else KpChromeBindings.SaveCredentials(binding.Device, enc);
                                }
                                KpChromeBindings.Observe(binding, "active", KpImapAutoLogin.ParseDays(codeResult));
                                KpImapAutoLogin.RecordSuccess(binding.Slot);
                                KpImapAutoLogin.OnManualSignInActive();
                                codeResult.Remove("submitted");
                                return Json(codeResult, (int)codeResp.StatusCode);
                            }
                            if (cErr is "code_rejected" or "challenge_expired")
                            {
                                if ((bool?)codeResult["can_retry"] == true)
                                    await KpImapAutoLogin.TryCancelWorkerAsync(worker, secret, scope, autoChallenge);
                                KpImapAutoLogin.TripBreaker(cErr, binding.Slot, untilMs: 0);
                                codeResult.Remove("submitted");
                                return Json(codeResult, (int)codeResp.StatusCode);
                            }
                            codeResult.Remove("submitted");
                            return Json(codeResult, (int)codeResp.StatusCode);
                        }
                    }
                    if (timedOut && input.Slot != null)
                        KpImapAutoLogin.TripBreaker("code_timeout", binding.Slot, untilMs: HomeDb.Now() + 30 * 60_000L);
                }
                else
                {
                    if (imapCode != null && Regex.IsMatch(imapCode, @"\A\d{6}\z")
                        && input.Slot != null && owner?.Admin == true && Guard.AdminWrite(Request, HttpContext))
                        result["imap_code"] = imapCode;
                    else if (ambiguous) result["imap_ambiguous"] = true;
                    else if (timedOut) result["imap_timeout"] = true;
                }
            }
            if (input.Action == "start" && (bool?)result["submitted"] == true)
            {
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
                string encrypted = input.Remember
                    ? KpChromeCredentials.Seal(secret, binding.Device, input.Login.Trim(), input.Password) : null;
                if (state == "active")
                {
                    if (encrypted == null) KpChromeBindings.ForgetCredentials(binding.Device);
                    else KpChromeBindings.SaveCredentials(binding.Device, encrypted);
                }
                else if (state == "code_required" && (string)result["challenge"] is string challenge)
                    pendingChromeCredentials[binding.Slot] = new(scope, challenge, encrypted, HomeDb.Now() + 180_000);
            }
            if (input.Action == "code" && (state == "active" || (bool?)result["can_retry"] != true)
                && pendingChromeCredentials.TryGetValue(binding.Slot, out var pending)
                && pending.Scope == scope && pending.Challenge == input.Challenge)
            {
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
                if (state == "active" && pending.Until >= HomeDb.Now())
                {
                    if (pending.Ciphertext == null) KpChromeBindings.ForgetCredentials(binding.Device);
                    else KpChromeBindings.SaveCredentials(binding.Device, pending.Ciphertext);
                }
            }
            result.Remove("submitted");
            if (response.IsSuccessStatusCode && (string)result["state"] is "active" or "login_required")
            {
                KpChromeBindings.Observe(binding, (string)result["state"],
                    result["subscription_days"]?.Type == JTokenType.Integer
                        && int.TryParse(result["subscription_days"].ToString(), out int days) ? days : null);
                if ((string)result["state"] == "active") KpImapAutoLogin.OnManualSignInActive();
            }
            else if ((int)response.StatusCode >= 500) KpChromeBindings.Observe(binding, "unavailable");
            return Json(result, (int)response.StatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
        {
            return Json(new { error = "browser_unavailable" }, 502);
        }
        finally
        {
            if (imapSess != null) await imapSess.DisposeAsync();
            lock (playbackLock) movingSlots.Remove(binding.Slot);
            if (enteredGate) KpImapAutoLogin.LeaveManualGate();
        }
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/status")]
    public async Task<ActionResult> Status()
    {
        if (KpBrowser.ManagedCapture) return CurrentChromeSession();
        string prof = Prof(strict: true);
        if (KpBrowser.CaptureCardMode) return Json(new { authorized = false, profile = prof, capture_card = KpBrowser.CaptureCard != null });
        if (!KpStore.HasToken(prof)) return Json(new { authorized = false, profile = prof });

        string tok = await KpStore.Token(prof);
        if (tok == null) return Json(new { authorized = false, profile = prof, reason = "token_refresh_failed" });
        return Json(new { authorized = true, profile = prof });
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/auth/start")]
    public async Task<ActionResult> AuthStart()
    {
        if (KpBrowser.CaptureEnabled) return ChromeSessionRequired();
        string prof = Prof(strict: true);
        try
        {
            var (code, body) = await KpStore.Send(HttpMethod.Post, KpStore.DeviceUrl("device_code"), profile: prof);
            if (code != 200) return Json(new { error = "start_failed", http = code }, 502);

            var j = JObject.Parse(body);
            int exp = (int)(j["expires_in"] ?? 300);
            KpStore.SetPending(prof, (string)j["code"], exp);
            return Json(new
            {
                profile = prof,
                user_code = (string)j["user_code"],
                verification_uri = (string)j["verification_uri"],
                interval = (int)(j["interval"] ?? 5),
                expires_in = exp
            });
        }
        catch (Exception ex)
        {
            return Json(new { error = "unreachable", message = ex.GetType().Name }, 502);
        }
    }

    [HttpGet, AllowAnonymous]
    [Route("kp/auth/poll")]
    public async Task<ActionResult> AuthPoll()
    {
        if (KpBrowser.CaptureEnabled) return ChromeSessionRequired();
        string prof = Prof(strict: true);
        string device = KpStore.GetPending(prof);
        if (device == null) return Json(new { status = "expired" });

        try
        {
            var box = KpStore.Profile(KpStore.Load(), prof);
            string extra = "code=" + Uri.EscapeDataString(device)
                + "&username=" + Uri.EscapeDataString(KpStore.Clean((string)box?["device_user"]))
                + "&timestamp=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var (code, body) = await KpStore.Send(HttpMethod.Post, KpStore.DeviceUrl("device_token", extra), profile: prof);

            if (code == 200)
            {
                var token = JObject.Parse(body);
                KpStore.SaveTokens(prof, token);
                try
                {
                    var (userCode, userBody) = await KpStore.Send(HttpMethod.Get, KpStore.Api + "/v1/user", (string)token["access_token"], profile: prof);
                    if (userCode == 200) KpStore.RememberUser(prof, userBody);
                }
                catch { }
                bool applied = await KpStore.ApplyPreset(prof);
                return Json(new { status = "ok", preset_applied = applied });
            }

            string err = null;
            try { err = (string)JObject.Parse(body)["error"]; } catch { }
            if (err == "authorization_pending") return Json(new { status = "pending" });
            if (err == "code_expired" || err == "authorization_expired") return Json(new { status = "expired" });
            return Json(new { status = "error", http = code, error = err }, 502);
        }
        catch (Exception ex)
        {
            return Json(new { status = "error", message = ex.GetType().Name }, 502);
        }
    }

    // Повторно применить подпись и пресет HEVC/HDR/4K профиля
    [HttpGet, HttpPost, AllowAnonymous]
    [Route("kp/profile/apply")]
    public async Task<ActionResult> ProfileApply()
    {
        if (KpBrowser.CaptureEnabled) return ChromeSessionRequired();
        string prof = Prof(strict: true);
        bool ok = await KpStore.ApplyPreset(prof);
        return Json(new { profile = prof, applied = ok }, ok ? 200 : 502);
    }

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("kp/auth/reset")]
    public async Task<ActionResult> AuthReset()
    {
        if (KpBrowser.CaptureEnabled) return ChromeSessionRequired();
        string prof = Prof(strict: true);
        var o = KpStore.Load();
        var p = KpStore.Profile(o, prof);

        // освобождаем слот в аккаунте (лимит устройств); если не вышло — токен всё равно забываем
        bool unlinked = false;
        string tok = (string)p["access_token"];
        if (!string.IsNullOrEmpty(tok))
        {
            try
            {
                var (code, _) = await KpStore.PostForm(KpStore.Api + "/v1/device/unlink", new(), tok);
                unlinked = code == 200;
            }
            catch { }
        }

        p.Remove("access_token");
        p.Remove("refresh_token");
        p.Remove("expires_at");
        p.Remove("device_id");
        p.Remove("acct_gen");
        KpStore.Write(o);
        return Json(new { authorized = false, profile = prof, unlinked });
    }

    sealed class PlaybackSession
    {
        public readonly string Ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        public string Device, Profile, Owner, Boot, Sandbox, Worker, Title, Attempt;
        public KpChromeBindings.Binding Binding;
        public long Item, PositionMs, ExpectedDurationMs;
        public bool Serial, Restart, AllowAc3, Preparing;
        public volatile bool Revoked;
        public volatile bool LoginRequired;
        long _updated = Environment.TickCount64;
        public long Updated
        {
            get => Volatile.Read(ref _updated);
            set => Volatile.Write(ref _updated, value);
        }
        public Task RetireTask;
    }

    static bool MatchesToken(string a, string b)
        => a != null && b != null && a.Length == b.Length
           && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    static readonly object playbackLock = new();
    static readonly ConcurrentDictionary<string, PlaybackSession> playbackSessions = new();
    static readonly HashSet<string> movingSlots = new();
    static readonly HashSet<string> movingTargets = new();
    static readonly TimeSpan PlaybackLifetime = TimeSpan.FromMinutes(35);

    static void PrunePlayback()
    {
        long floor = Environment.TickCount64 - (long)PlaybackLifetime.TotalMilliseconds;
        foreach (var key in playbackSessions.Where(p => p.Value.Updated < floor).Select(p => p.Key).ToArray())
            playbackSessions.TryRemove(key, out _);
    }

    internal static (HashSet<string> BusySlots, HashSet<string> MovingSlots) SnapshotCatalogSlotActivity()
    {
        lock (playbackLock)
        {
            PrunePlayback();
            var busy = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in playbackSessions.Values)
            {
                if (!p.Revoked && p.Binding?.Slot != null)
                    busy.Add(p.Binding.Slot);
            }
            return (busy, new HashSet<string>(movingSlots, StringComparer.Ordinal));
        }
    }

    static JObject PlaybackRequest(PlaybackSession session, int season, int episode, int voice,
        string operation, string resource, string range = "", int generation = 0)
    {
        var req = new JObject
        {
            ["playback"] = session.Ticket, ["device"] = session.Device, ["profile"] = session.Profile,
            ["account"] = KpBrowser.PlaybackAccount(session.Profile), ["serial"] = session.Serial,
            ["item"] = session.Item, ["season"] = season, ["episode"] = episode, ["voice"] = voice,
            ["operation"] = operation, ["resource"] = resource, ["range"] = range, ["generation"] = generation,
            ["max_height"] = session.Binding?.MaxHeight ?? 0, ["title"] = session.Title ?? ""
        };
        if (operation == "start")
        {
            req["position_ms"] = session.PositionMs;
            req["expected_duration_ms"] = session.ExpectedDurationMs;
            req["restart"] = session.Restart;
            req["allow_ac3"] = session.AllowAc3;
        }
        return req;
    }

    static bool ValidPlaybackEpisode(bool serial, int season, int episode, int voice)
        => season >= 0 && season <= 400 && (serial || season == 0)
            && episode >= 1 && episode <= 5000 && voice >= 0 && voice <= 1000;

    [HttpGet, AllowAnonymous, Route("kp/chrome/bindings")]
    public ActionResult ChromeBindings()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        if (!KpBrowser.ManagedCapture || HomeDb.SandboxId != null) return StatusCode(404);
        var slots = KpBrowser.CaptureSlots().Select(KpChromeBindings.Read).Where(slot => slot != null)
            .Select(slot => new { slot = slot.Slot, device = slot.Device, revision = slot.Revision,
                state = KpBrowser.CaptureState(slot), observed = slot.Observed, subscription_days = slot.SubscriptionDays,
                max_height = slot.MaxHeight, can_recover = HasChromeCredentials(slot), auto_mode = slot.AutoMode,
                has_device_credentials = slot.Device != null && KpChromeBindings.ReadCredentials(slot.Device) != null }).ToArray();
        bool hasUsable = KpBrowser.HasAnyUsableSlot();
        return Json(new { slots, has_usable_slot = hasUsable, kp_inactive = !hasUsable,
            sign_in = KpBrowser.CaptureSessionKey?.Length >= 32,
            catalogue_sign_in = KpBrowser.CaptureCatalogueSignIn });
    }

    internal static (KpChromeBindings.Binding Binding, string Worker, string BusyError) TryBeginImapSlot(string slot)
    {
        if (!KpBrowser.ManagedCapture || HomeDb.SandboxId != null) return (null, null, "not_managed");
        lock (playbackLock)
        {
            PrunePlayback();
            var binding = KpChromeBindings.Read(slot);
            string worker = KpBrowser.CaptureWorker(binding);
            if (binding?.Device == null || worker == null) return (null, null, "chrome_slot_unassigned");
            if (KpBrowser.CaptureState(binding) != "login_required") return (null, null, "recovery_not_needed");
            if (!HasChromeCredentials(binding)) return (null, null, "credentials_required");
            if (!binding.AutoMode) return (null, null, "manual_mode");
            if (movingSlots.Contains(slot)) return (null, null, "chrome_busy");
            bool livePlayback = playbackSessions.Values.Any(p => p.Binding?.Slot == slot && !p.Revoked && !p.LoginRequired);
            if (livePlayback) return (null, null, "chrome_busy");
            movingSlots.Add(slot);
            return (binding, worker, null);
        }
    }

    internal static void EndImapSlot(string slot)
    {
        lock (playbackLock) movingSlots.Remove(slot);
    }

    internal static bool IsImapSlotRevisionCurrent(string slot, long revision)
        => KpChromeBindings.Read(slot)?.Revision == revision;

    bool ImapAdminOk(out ActionResult denied)
    {
        if (!KpBrowser.ManagedCapture || HomeDb.SandboxId != null)
        {
            denied = StatusCode(404);
            return false;
        }
        if (HomeMedia.Profiles.Current?.Admin != true || !Guard.AdminWrite(Request, HttpContext))
        {
            denied = Json(new { error = "admin_required" }, 403);
            return false;
        }
        denied = null;
        return true;
    }

    async Task<JObject> ReadBodyJsonAsync()
    {
        using var reader = new StreamReader(Request.Body, Encoding.UTF8);
        string raw = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(raw)) return new JObject();
        try { return JObject.Parse(raw); }
        catch { return null; }
    }

    [HttpGet, AllowAnonymous, Route("kp/chrome/imap")]
    public ActionResult GetChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        Response.Headers["Cache-Control"] = "no-store";
        return Json(KpImapAutoLogin.PublicStatus());
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap")]
    public async Task<ActionResult> SaveChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        var body = await ReadBodyJsonAsync();
        if (body == null) return Json(new { error = "bad_request" }, 400);
        var (status, json) = KpImapAutoLogin.SaveConfig(body);
        return Json(json, status);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap/test")]
    public async Task<ActionResult> TestChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        var body = await ReadBodyJsonAsync();
        if (body == null) return Json(new { error = "bad_request" }, 400);
        var (status, json) = await KpImapAutoLogin.TestConfigAsync(body, HttpContext.RequestAborted);
        return Json(json, status);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap/credentials")]
    public async Task<ActionResult> SaveChromeSharedCredentials()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        var body = await ReadBodyJsonAsync();
        if (body == null) return Json(new { error = "bad_request" }, 400);
        var (status, json) = KpImapAutoLogin.SaveSharedCredentials(body);
        return Json(json, status);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap/reset")]
    public ActionResult ResetChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        KpImapAutoLogin.ResetBreakerAll();
        return Json(KpImapAutoLogin.PublicStatus());
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap/recover")]
    public async Task<ActionResult> RecoverChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        var body = await ReadBodyJsonAsync();
        string slot = (string)body?["slot"];
        long? revision = (long?)body?["revision"];
        if (string.IsNullOrWhiteSpace(slot) || revision is not >= 1)
            return Json(new { error = "bad_request" }, 400);
        var (status, json) = KpImapAutoLogin.EnqueueManual(slot, revision.Value);
        return Json(json, status);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/imap/cancel")]
    public ActionResult CancelChromeImap()
    {
        if (!ImapAdminOk(out var denied)) return denied;
        bool cancelled = KpImapAutoLogin.CancelActive();
        return Json(new { cancelled });
    }

    public sealed class ChromeMoveRequest
    {
        public string Slot { get; set; }
        public string Device { get; set; }
        public long Revision { get; set; }
    }

    [HttpGet, AllowAnonymous, Route("kp/chrome/surf/status")]
    public ActionResult ChromeSurfStatus()
    {
        if (!Guard.Ok(Request)) return Json(new { error = "forbidden" }, 403);
        return Json(KpPassiveSurf.Status());
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/surf/start")]
    public ActionResult ChromeSurfStart(string scope = null, int? max_cards = null, int? max_minutes = null, bool? secondary_only = null)
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        var (code, body) = KpPassiveSurf.StartManual(scope, max_cards, max_minutes, secondary_only);
        return Json(body, code);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/surf/stop")]
    public ActionResult ChromeSurfStop()
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        var (code, body) = KpPassiveSurf.StopManual();
        return Json(body, code);
    }

    [HttpPost, AllowAnonymous, Route("kp/chrome/bindings/move")]
    public async Task<ActionResult> MoveChromeBinding([FromBody] ChromeMoveRequest request)
    {
        if (!Guard.AdminWrite(Request, HttpContext)) return Json(new { error = "admin_required" }, 403);
        if (!KpBrowser.ManagedCapture || HomeDb.SandboxId != null) return StatusCode(404);
        if (request == null || !DeviceStore.ValidId(request.Slot)
            || (request.Device != null && !DeviceStore.ValidId(request.Device)) || request.Revision < 1)
            return Json(new { error = "bad_binding" }, 400);
        KpChromeBindings.Binding binding;
        PlaybackSession[] revoked;
        lock (playbackLock)
        {
            if (!KpBrowser.CaptureSlots().Contains(request.Slot)) return StatusCode(404);
            binding = KpChromeBindings.Read(request.Slot);
            if (binding == null || binding.Revision != request.Revision || movingSlots.Contains(request.Slot))
                return Json(new { error = "binding_conflict" }, 409);
            if (binding.Device == request.Device) return StatusCode(204);
            if (request.Device != null)
            {
                if (!HomeDb.With(c => HomeDb.Query(c, "SELECT 1 FROM devices WHERE id=@device", ("@device", request.Device)).Any()))
                    return Json(new { error = "device_unknown" }, 404);
                if (movingTargets.Contains(request.Device) || KpChromeBindings.ForDevice(request.Device) != null)
                    return Json(new { error = "device_already_bound" }, 409);
                movingTargets.Add(request.Device);
            }
            movingSlots.Add(binding.Slot);
            revoked = playbackSessions.Values.Where(p => p.Binding?.Slot == binding.Slot).ToArray();
            foreach (var session in revoked) session.Revoked = true;
        }
        try
        {
            foreach (var session in revoked)
                if (!await ClosePlayback(session)) return Json(new { error = "capture_stopping" }, 503);
            lock (playbackLock)
            {
                foreach (var session in revoked) playbackSessions.TryRemove(session.Ticket, out _);
                if (!KpChromeBindings.Move(binding, request.Device)) return Json(new { error = "binding_conflict" }, 409);
                pendingChromeCredentials.TryRemove(binding.Slot, out _);
                return StatusCode(204);
            }
        }
        finally
        {
            lock (playbackLock)
            {
                movingSlots.Remove(binding.Slot);
                if (request.Device != null) movingTargets.Remove(request.Device);
            }
        }
    }

    static bool ValidPreparation(string value) => value?.Length == 32 && value.All(Uri.IsHexDigit);

    [HttpGet, AllowAnonymous, Route("kp/playback/preparation")]
    public async Task<ActionResult> PlaybackPreparation(string attempt)
    {
        Response.Headers["Cache-Control"] = "no-store";
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return StatusCode(401);
        if (owner.Child || !ValidPreparation(attempt)) return StatusCode(404);
        string device = KpBrowser.PlaybackDevice(owner.Device);
        PlaybackSession session;
        lock (playbackLock)
        {
            session = playbackSessions.Values.FirstOrDefault(p => p.Attempt == attempt && p.Preparing && !p.Revoked
                && p.Owner == owner.Id && p.Device == device && p.Boot == owner.Boot && p.Sandbox == HomeDb.SandboxId);
        }
        if (session?.Worker == null) return StatusCode(404);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var upstream = await KpBrowser.Playback(session.Worker, new JObject
            {
                ["operation"] = "preparation", ["device"] = session.Device, ["playback"] = session.Ticket
            }, timeout.Token);
            if (upstream.StatusCode == HttpStatusCode.NotFound) return NoContent();
            if (!upstream.IsSuccessStatusCode) return StatusCode((int)upstream.StatusCode);
            string stage = (string)JObject.Parse(await upstream.Content.ReadAsStringAsync(timeout.Token))["stage"];
            lock (playbackLock)
                if (session.Revoked || !session.Preparing || session.Attempt != attempt || !playbackSessions.ContainsKey(session.Ticket))
                    return StatusCode(404);
            return stage is "browser" or "card" or "season" or "episode" or "video" ? Json(new { stage }) : StatusCode(404);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        { return StatusCode(503); }
    }

    static readonly ConcurrentDictionary<string, long> warmLastSentMs = new(StringComparer.OrdinalIgnoreCase);

    [HttpPost, AllowAnonymous, Route("kp/playback/warm")]
    public async Task<ActionResult> WarmPlayback()
    {
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
        if (owner.Child) return Json(new { error = "profile_forbidden" }, 403);
        if (!KpBrowser.CaptureEnabled || !KpBrowser.ManagedCapture) return Json(new { status = "unconfigured" });
        var binding = KpBrowser.CaptureBinding(owner.Device);
        string worker = KpBrowser.CaptureWorker(binding);
        if (binding == null || string.IsNullOrEmpty(worker)) return Json(new { status = "unassigned" });
        string state = KpBrowser.CaptureState(binding);
        if (!KpBrowser.IsSlotUsable(binding))
        {
            if (state == "login_required" && binding.SubscriptionDays != 0) KpImapAutoLogin.TrySchedule(binding.Slot);
            return Json(new { status = binding.SubscriptionDays == 0 ? "expired" : state });
        }
        KpPassiveSurf.NoteLiveActivity(binding.Slot);
        lock (playbackLock)
        {
            PrunePlayback();
            if (movingSlots.Contains(binding.Slot)
                || playbackSessions.Values.Any(p => !p.Revoked && p.Binding?.Slot == binding.Slot))
                return Json(new { status = "busy" });
        }
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (warmLastSentMs.TryGetValue(worker, out long lastMs) && nowMs - lastMs < 10_000)
            return Json(new { status = "debounced" });
        warmLastSentMs[worker] = nowMs;
        if (warmLastSentMs.Count > 64)
        {
            foreach (var kv in warmLastSentMs.ToArray())
                if (nowMs - kv.Value > 60_000) warmLastSentMs.TryRemove(kv.Key, out _);
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var request = new HttpRequestMessage(HttpMethod.Post, worker + "/v1/playback/warm");
            request.Headers.ConnectionClose = true;
            if (!string.IsNullOrEmpty(KpBrowser.CaptureSessionKey))
                request.Headers.Add("X-Kp-Session-Key", KpBrowser.CaptureSessionKey);
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
            using var response = await KpBrowser.SendCaptureSession(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return Json(new { status = "unavailable" });
            string raw = await response.Content.ReadAsStringAsync(timeout.Token);
            return Content(raw, "application/json");
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            return Json(new { status = "unavailable" });
        }
    }

    [HttpPost, AllowAnonymous, Route("kp/playback/start")]
    public async Task<ActionResult> StartPlayback(long id, int season, int episode, int voice,
        bool serial = false, string title = null, string attempt = null, long tmdb = 0,
        long position_ms = 0, long expected_duration_ms = 0, bool restart = false, bool allow_ac3 = false,
        string replace_ticket = null, string replace_attempt = null)
    {
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
        if (owner.Child) return Json(new { error = "profile_forbidden" }, 403);
        if (!KpBrowser.CaptureEnabled) return Json(new { error = "chrome_playback_unconfigured" }, 503);
        KpPassiveSurf.NoteLiveActivity(KpBrowser.CaptureBinding(owner.Device)?.Slot);
        if (id < 1 || !ValidPlaybackEpisode(serial, season, episode, voice)) return Json(new { error = "playback_episode" }, 400);
        if (position_ms < 0 || position_ms > 86_400_000 || expected_duration_ms < 0 || expected_duration_ms > 86_400_000)
            return Json(new { error = "playback_position" }, 400);
        bool hasReplaceTicket = !string.IsNullOrEmpty(replace_ticket);
        bool hasReplaceAttempt = !string.IsNullOrEmpty(replace_attempt);
        if (hasReplaceTicket && hasReplaceAttempt) return Json(new { error = "bad_replace" }, 400);
        if (hasReplaceTicket && !Regex.IsMatch(replace_ticket, @"\A[0-9a-f]{64}\z")) return Json(new { error = "bad_replace" }, 400);
        if (hasReplaceAttempt && !ValidPreparation(replace_attempt)) return Json(new { error = "bad_replace" }, 400);
        if (KpBrowser.CaptureCardMode && (KpBrowser.CaptureCard?.KinoPub != id || !KpBrowser.CaptureAllowsEpisode(serial, season, episode)))
            return Json(new { error = "chrome_pilot_item" }, 404);
        string media = serial ? "tv" : "movie";
        if (KpBrowser.CaptureMappedCatalog)
        {
            if (KpMap.CachedMediaForCapture(id, tmdb, media) != media)
                return Json(new { error = "chrome_catalog_unmapped" }, 404);
            if (serial ? season < 1 : season != 0 || episode != 1)
                return Json(new { error = "playback_episode" }, 400);
        }
        string profile = Prof();
        if (string.IsNullOrEmpty(profile)) return Json(new { error = "kp_profile" }, 400);
        string validAttempt = ValidPreparation(attempt) ? attempt : null;
        long resolvedTmdb = tmdb > 0 ? tmdb : KpMap.TmdbForKp(id, media);
        bool directOpen = resolvedTmdb > 0 && ProfileLibrary.Has(media, resolvedTmdb, "my");
        var session = new PlaybackSession
        {
            Device = KpBrowser.PlaybackDevice(owner.Device), Owner = owner.Id, Boot = owner.Boot, Profile = profile,
            Sandbox = HomeDb.SandboxId, Item = id, Serial = serial, Attempt = validAttempt,
            Preparing = validAttempt != null,
            PositionMs = restart ? 0 : position_ms, ExpectedDurationMs = expected_duration_ms,
            Restart = restart, AllowAc3 = allow_ac3,
            Title = directOpen ? null : (title?.Trim() is { Length: > 0 and <= 160 } name
                ? name
                : ((string)KpMap.CardForKp(id)?["title"])?.Trim() is { Length: > 0 and <= 160 } mappedName
                    ? mappedName
                    : null)
        };
        PlaybackSession[] sameDevice;
        lock (playbackLock)
        {
            session.Binding = KpBrowser.ManagedCapture ? KpBrowser.CaptureBinding(owner.Device) : null;
            session.Worker = KpBrowser.CaptureWorker(session.Binding);
            if (string.IsNullOrEmpty(session.Worker))
                return Json(new { error = "chrome_slot_unassigned" }, 503);
            if (session.Binding != null && movingSlots.Contains(session.Binding.Slot))
                return Json(new { error = "chrome_slot_moving" }, 409);
            PrunePlayback();
            if (playbackSessions.Values.Where(p => !p.Revoked && p.Device != session.Device).Select(p => p.Device).Distinct().Count() >= 5)
                return Json(new { error = "browser_capacity" }, 503);
            if (session.Binding != null && playbackSessions.Values.Any(p => !p.Revoked && p.Binding?.Slot == session.Binding.Slot
                && (p.Device != session.Device || p.Sandbox != session.Sandbox)))
                return Json(new { error = "binding_conflict" }, 409);
            sameDevice = playbackSessions.Values.Where(p => p.Device == session.Device && p.Sandbox == session.Sandbox && !p.Revoked).ToArray();
            if (session.Binding != null)
            {
                foreach (var prev in sameDevice)
                {
                    bool sameBinding = prev.Binding != null && prev.Binding.Slot == session.Binding.Slot && prev.Binding.Revision == session.Binding.Revision;
                    if (!sameBinding) continue;
                    bool allowed = (hasReplaceTicket && MatchesToken(prev.Ticket, replace_ticket))
                        || (hasReplaceAttempt && MatchesToken(prev.Attempt, replace_attempt))
                        || (!string.IsNullOrEmpty(session.Boot) && prev.Boot != session.Boot)
                        || prev.Owner != session.Owner;
                    if (!allowed)
                        return Json(new { error = "browser_capacity" }, 503);
                }
            }
            foreach (var prev in sameDevice) prev.Revoked = true;
            playbackSessions[session.Ticket] = session;
        }
        foreach (var prev in sameDevice) _ = EnsureRetirePlayback(prev);
        bool prepared = false;
        bool needsSignIn = false;
        using var startDeadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
        startDeadline.CancelAfter(TimeSpan.FromSeconds(110));
        try
        {
            using var upstream = await KpBrowser.Playback(session.Worker, PlaybackRequest(session, season, episode, voice, "start", "index"), startDeadline.Token);
            if (!upstream.IsSuccessStatusCode)
            {
                string payload = await upstream.Content.ReadAsStringAsync(startDeadline.Token);
                if (session.Revoked)
                    return Json(new { error = "playback_replaced" }, 409);
                if (session.Binding != null)
                {
                    if (upstream.StatusCode == HttpStatusCode.Unauthorized && (string)JObject.Parse(payload)["error"] == "browser_login")
                    {
                        needsSignIn = true;
                        session.LoginRequired = true;
                        ObservePlayback(session, "login_required");
                        KpImapAutoLogin.TrySchedule(session.Binding.Slot, 5000);
                    }
                    else if ((int)upstream.StatusCode is 502 or 504)
                        ObservePlayback(session, "unavailable");
                }
                if ((int)upstream.StatusCode == 429)
                {
                    string retryAfter = upstream.Headers.TryGetValues("Retry-After", out var raValues)
                        ? raValues.FirstOrDefault()
                        : null;
                    if (string.IsNullOrEmpty(retryAfter))
                    {
                        try { retryAfter = ((int?)JObject.Parse(payload)["retry_after"])?.ToString(); } catch { }
                    }
                    if (!string.IsNullOrEmpty(retryAfter))
                        Response.Headers["Retry-After"] = retryAfter;
                }
                return Json(payload, (int)upstream.StatusCode);
            }
            lock (playbackLock)
                prepared = !session.Revoked && playbackSessions.ContainsKey(session.Ticket);
            double capturePosition = 0;
            double captureDuration = 0;
            double captureStartOffset = 0;
            int captureGeneration = 0;
            if (session.Worker != null
                && (!upstream.Headers.TryGetValues("X-Capture-Position", out var positions)
                    || !double.TryParse(positions.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out capturePosition)
                    || !double.IsFinite(capturePosition) || capturePosition < 0))
            {
                prepared = false;
                return Json(new { error = "capture_position_unavailable" }, 502);
            }
            if (session.Worker != null
                && (!upstream.Headers.TryGetValues("X-Capture-Duration", out var durations)
                    || !double.TryParse(durations.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out captureDuration)
                    || !double.IsFinite(captureDuration) || captureDuration <= 0 || captureDuration > 86400))
            {
                prepared = false;
                return Json(new { error = "capture_duration_unavailable" }, 502);
            }
            if (upstream.Headers.TryGetValues("X-Capture-Start-Offset", out var offsets)
                && double.TryParse(offsets.FirstOrDefault(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out double parsedOffset)
                && double.IsFinite(parsedOffset) && parsedOffset >= 0)
                captureStartOffset = parsedOffset;
            if (upstream.Headers.TryGetValues("X-Capture-Generation", out var gens)
                && int.TryParse(gens.FirstOrDefault(), out int parsedGen) && parsedGen >= 0)
                captureGeneration = parsedGen;
            JArray captureVoices = new JArray();
            if (session.Worker != null && upstream.Headers.TryGetValues("X-Capture-Voices", out var voiceHeaders))
            {
                try { captureVoices = JArray.Parse(voiceHeaders.First()); }
                catch (JsonException) { prepared = false; return Json(new { error = "capture_audio_unavailable" }, 502); }
            }
            int captureVoice = voice;
            if (upstream.Headers.TryGetValues("X-Capture-Voice", out var selectedVoices)
                && int.TryParse(selectedVoices.FirstOrDefault(), out int selectedVoice) && selectedVoice is >= 0 and <= 1000)
                captureVoice = selectedVoice;
            int captureHeight = 0;
            if (upstream.Headers.TryGetValues("X-Capture-Height", out var heightHeaders)
                && int.TryParse(heightHeaders.FirstOrDefault(), out int parsedHeight)
                && parsedHeight is 480 or 720 or 1080 or 2160)
                captureHeight = parsedHeight;
            if (prepared)
            {
                int? days = upstream.Headers.TryGetValues("X-Capture-Subscription-Days", out var daysHeaders)
                    && int.TryParse(daysHeaders.FirstOrDefault(), out int parsedDays) ? parsedDays : null;
                ObservePlayback(session, "active", days);
                if (session.Worker != null && (captureVoices.Count > 0 || captureHeight > 0))
                {
                    KpItemStore.RememberCapturePlayback(id, captureVoices, captureHeight);
                    AltsController.InvalidateKp();
                }
            }
            long capturePositionMs = (long)Math.Round(capturePosition * 1000.0);
            long captureStartOffsetMs = (long)Math.Round(captureStartOffset * 1000.0);
            long captureDurationMs = (long)Math.Round(captureDuration * 1000.0);
            bool durationMismatch = expected_duration_ms > 0
                && Math.Abs(captureDurationMs - expected_duration_ms) > Math.Max(15_000L, expected_duration_ms / 20);
            return prepared
                ? Json(new { ticket = session.Ticket, capture_pilot = session.Worker != null,
                    generation = captureGeneration, position_ms = capturePositionMs,
                    start_offset_ms = captureStartOffsetMs, duration_ms = captureDurationMs,
                    duration_mismatch = durationMismatch, voice = captureVoice, voices = captureVoices,
                    capture_position_ms = capturePositionMs, capture_duration_ms = captureDurationMs,
                    capture_voice = captureVoice, capture_voices = captureVoices,
                    quality_height = captureHeight })
                : Json(new { error = "playback_replaced" }, 409);
        }
        catch (HttpRequestException) { ObservePlayback(session, "unavailable"); return Json(new { error = "browser_unavailable" }, 502); }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        { ObservePlayback(session, "unavailable"); return Json(new { error = "browser_timeout" }, 504); }
        catch (JsonException) { ObservePlayback(session, "unavailable"); return Json(new { error = "bad_browser" }, 502); }
        finally
        {
            lock (playbackLock) session.Preparing = false;
            if (!prepared)
            {
                lock (playbackLock) session.Revoked = true;
                if (needsSignIn) await EnsureRetirePlayback(session);
                else _ = EnsureRetirePlayback(session);
            }
        }
    }

    static void ObservePlayback(PlaybackSession session, string status, int? days = null)
    {
        if (session.Binding == null) return;
        lock (playbackLock)
            if (!session.Revoked && playbackSessions.ContainsKey(session.Ticket) && !movingSlots.Contains(session.Binding.Slot))
                KpChromeBindings.Observe(session.Binding, status, days);
    }

    static Task EnsureRetirePlayback(PlaybackSession session)
    {
        lock (playbackLock)
        {
            if (session.RetireTask != null && !session.RetireTask.IsCompleted)
                return session.RetireTask;
            return session.RetireTask = Task.Run(() => RetirePlayback(session));
        }
    }

    static async Task RetirePlayback(PlaybackSession session)
    {
        bool stopped = await ClosePlayback(session);
        if (stopped || session.Binding == null)
            playbackSessions.TryRemove(session.Ticket, out _);
    }

    static async Task<bool> ClosePlayback(PlaybackSession session)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var result = await KpBrowser.Playback(session.Worker, new JObject
            {
                ["playback"] = session.Ticket, ["device"] = session.Device, ["stop"] = true
            }, timeout.Token);
            return result.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException || ex is OperationCanceledException) { return false; }
    }

    [HttpPost, AllowAnonymous, Route("kp/playback/stop")]
    public ActionResult StopPlayback(string ticket)
    {
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
        if (string.IsNullOrEmpty(ticket) || !Regex.IsMatch(ticket, @"\A[0-9a-f]{64}\z")) return StatusCode(204);
        PlaybackSession session;
        lock (playbackLock)
        {
            if (!playbackSessions.TryGetValue(ticket, out session)) return StatusCode(204);
            if (KpBrowser.PlaybackDevice(owner.Device) != session.Device || HomeDb.SandboxId != session.Sandbox)
                return StatusCode(403);
            session.Revoked = true;
        }
        _ = EnsureRetirePlayback(session);
        return StatusCode(204);
    }

    [HttpPost, AllowAnonymous, Route("kp/playback/control")]
    public async Task<ActionResult> ControlPlayback(string ticket, int sequence,
        [FromQuery(Name = "action")] string command, double? position = null, bool playing = false, int? voice = null,
        int season = 0, int episode = 1)
    {
        if (!KpBrowser.CaptureEnabled) return StatusCode(404);
        bool reposition = command is "seek" or "selectAudio" or "openEpisode";
        if (sequence < 1 || command is not ("pause" or "resume" or "seek" or "selectAudio" or "openEpisode")
            || (reposition && (!position.HasValue || !double.IsFinite(position.Value) || position < 0 || position > 86400))
            || (command is "selectAudio" or "openEpisode" && (!voice.HasValue || voice < 0 || voice > 1000)))
            return Json(new { error = "playback_command" }, 400);
        var owner = HomeMedia.Profiles.Current;
        if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
        if (owner.Child) return StatusCode(403);
        PlaybackSession session;
        lock (playbackLock)
        {
            PrunePlayback();
            if (!playbackSessions.TryGetValue(ticket ?? "", out session) || session.Revoked) return StatusCode(410);
            if (owner.Id != session.Owner || KpBrowser.PlaybackDevice(owner.Device) != session.Device
                || HomeDb.SandboxId != session.Sandbox) return StatusCode(403);
            if (command == "openEpisode" && (!session.Serial || !ValidPlaybackEpisode(true, season, episode, voice.Value)))
                return Json(new { error = "playback_episode" }, 400);
            if (command == "openEpisode" && KpBrowser.CaptureCardMode && !KpBrowser.CaptureAllowsEpisode(true, season, episode))
                return Json(new { error = "chrome_pilot_item" }, 404);
            session.Updated = Environment.TickCount64;
        }
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var upstream = await KpBrowser.Playback(session.Worker, new JObject
                {
                    ["operation"] = "control", ["device"] = session.Device, ["playback"] = session.Ticket,
                    ["sequence"] = sequence, ["action"] = command, ["playing"] = playing, ["voice"] = voice,
                    ["episode_target"] = command == "openEpisode" ? $"s{season}e{episode}" : null,
                    ["position"] = reposition ? new JValue(position.Value) : JValue.CreateNull()
                }, HttpContext.RequestAborted);
                return Json(await upstream.Content.ReadAsStringAsync(HttpContext.RequestAborted), (int)upstream.StatusCode);
            }
            catch (HttpRequestException ex)
            {
                string inner = ex.InnerException is System.Net.Sockets.SocketException se
                    ? $"{se.GetType().Name}({se.SocketErrorCode}): {se.Message}"
                    : ex.InnerException != null ? $"{ex.InnerException.GetType().Name}: {ex.InnerException.Message}" : "none";
                Console.Error.WriteLine($"ControlPlayback HttpRequestException attempt={attempt + 1} cmd={command} seq={sequence}: {ex.GetType().Name}: {ex.Message}; inner={inner}");
                if (attempt == 0 && !HttpContext.RequestAborted.IsCancellationRequested)
                {
                    await Task.Delay(100, HttpContext.RequestAborted);
                    continue;
                }
                return Json(new { error = "browser_unavailable" }, 502);
            }
            catch (OperationCanceledException) { return Json(new { error = "browser_timeout" }, 504); }
        }
        return Json(new { error = "browser_unavailable" }, 502);
    }

    [HttpGet, HttpHead, AllowAnonymous, Route("kp/stream/{ticket}/{season:int}/{episode:int}/{voice:int}/{name}")]
    public async Task<ActionResult> PlaybackMedia(string ticket, int season, int episode, int voice, string name,
        [FromQuery] int generation = 0)
    {
        if (!Regex.IsMatch(ticket ?? "", @"\A[0-9a-f]{64}\z")
            || !Regex.IsMatch(name ?? "", @"\A(?:index\.m3u8|[0-9a-f]{32}\.(?:m3u8|bin))\z") || generation < 0)
            return StatusCode(404);
        if (!playbackSessions.TryGetValue(ticket, out var session) || session.Revoked || session.Sandbox != HomeDb.SandboxId)
            return StatusCode(410);
        if (!ValidPlaybackEpisode(session.Serial, season, episode, voice)) return StatusCode(400);
        session.Updated = Environment.TickCount64;
        string resource = name.Substring(0, name.IndexOf('.'));
        string range = resource == "index" ? "" : Request.Headers["Range"].ToString();
        try
        {
            using var upstream = await KpBrowser.Playback(session.Worker, PlaybackRequest(session, season, episode, voice, "media", resource, range, generation), HttpContext.RequestAborted);
            if (!upstream.IsSuccessStatusCode) return StatusCode((int)upstream.StatusCode);
            string contentType = upstream.Content.Headers.ContentType?.ToString() ?? "application/octet-stream";
            Response.Headers["Cache-Control"] = "private, no-store";
            if (upstream.Content.Headers.ContentRange != null)
                Response.Headers["Content-Range"] = upstream.Content.Headers.ContentRange.ToString();
            Response.StatusCode = (int)upstream.StatusCode;
            Response.ContentType = contentType;
            Response.ContentLength = upstream.Content.Headers.ContentLength;
            if (!HttpMethods.IsHead(Request.Method))
                await upstream.Content.CopyToAsync(Response.Body, HttpContext.RequestAborted);
            return new EmptyResult();
        }
        catch (HttpRequestException) when (!Response.HasStarted) { return StatusCode(502); }
        catch (OperationCanceledException) when (!Response.HasStarted) { return StatusCode(504); }
    }

    [HttpGet, HttpHead, AllowAnonymous]
    [Route("kp/live.m3u8")]
    [Route("kp/stream")]
    [Route("kp/stream/{u}.m3u8")]
    public ActionResult LegacyPlayback()
        => Json(new { error = "open_kinopub_in_browser" }, 410);

    [HttpGet, HttpPost, AllowAnonymous]
    [Route("kp/api/{**path}")]
    public async Task<ActionResult> Api(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains(".."))
            return Json(new { error = "bad_path" }, 400);

        if (KpBrowser.CaptureCardMode || KpBrowser.CaptureMappedCatalog)
        {
            var owner = HomeMedia.Profiles.Current;
            if (owner == null || !DeviceStore.ValidId(owner.Device)) return Json(new { error = "session_required" }, 401);
            if (owner.Child) return Json(new { error = "profile_forbidden" }, 403);
            bool mapped = KpBrowser.CaptureMappedCatalog;
            string unavailable = mapped ? "chrome_catalog_unmapped" : "chrome_pilot_item";
            if (!HttpMethods.IsGet(Request.Method) || !Regex.IsMatch(path, @"\Aitems/[1-9][0-9]{0,8}\z"))
                return Json(new { error = unavailable }, 404);
            long item = long.Parse(path.Substring("items/".Length));
            bool serial = KpBrowser.CaptureSeries;
            long requestedTmdbId = 0;
            if (mapped)
            {
                string requestedTmdb = Request.Query["catalog_tmdb"].FirstOrDefault();
                if (requestedTmdb != null && (!long.TryParse(requestedTmdb, out requestedTmdbId) || requestedTmdbId <= 0))
                    return Json(new { error = "bad_args" }, 400);
                string media = KpMap.CachedMediaForCapture(item, requestedTmdbId, Request.Query["catalog_media"].FirstOrDefault());
                if (media == null) return Json(new { error = unavailable }, 404);
                serial = media == "tv";
            }
            else if (KpBrowser.CaptureCard?.KinoPub != item)
                return Json(new { error = unavailable }, 404);
            if (mapped || KpBrowser.CaptureCatalog)
            {
                try
                {
                    string name = Request.Query["catalog_title"].FirstOrDefault()?.Trim();
                    string requested = Request.Query["catalog_season"].FirstOrDefault();
                    int selected = mapped ? 0 : -1;
                    if (requested != null && (!int.TryParse(requested, out selected) || selected < 0 || selected > 400
                        || (!serial && selected != 0))) return Json(new { error = "catalogue_season" }, 400);
                    if (mapped)
                    {
                        long resolvedTmdb = requestedTmdbId > 0 ? requestedTmdbId : KpMap.TmdbForKp(item, serial ? "tv" : "movie");
                        var card = KpMap.CardForKp(item);
                        var storedItem = KpItemStore.Get(item);
                        if (!serial && storedItem != null)
                            return await CachedItem((JObject)storedItem.DeepClone(), null, refreshPending: false, tmdbHint: resolvedTmdb);
                        if (serial)
                        {
                            Dictionary<int, int> aired = card != null ? KpUnified.AiredFromCard(card) : null;
                            if (aired == null && resolvedTmdb > 0)
                            {
                                try { aired = await KpUnified.AiredCounts(resolvedTmdb).WaitAsync(TimeSpan.FromSeconds(2.5), HttpContext.RequestAborted); }
                                catch (TimeoutException) { }
                            }
                            bool hasStoredSeason = selected > 0 && storedItem?["seasons"] is JArray ss
                                && ss.Children<JObject>().Any(s => (int?)s["number"] == selected && s["episodes"] is JArray es && es.Count > 0);
                            bool hit = storedItem != null && (selected == 0
                                ? (aired == null || KpItemStore.Covers(storedItem, aired))
                                : (aired != null && aired.TryGetValue(selected, out int ac)
                                    ? KpItemStore.CoversSeason(storedItem, selected, ac)
                                    : hasStoredSeason));
                            if (hit)
                            {
                                var clone = (JObject)storedItem.DeepClone();
                                AnnotateAiredCounts(clone, aired);
                                return await CachedItem(clone, null, refreshPending: false, tmdbHint: resolvedTmdb);
                            }
                            if (resolvedTmdb > 0 && aired != null && aired.Count > 0)
                            {
                                int targetSeason = selected > 0 ? selected : aired.Keys.Where(k => k > 0).DefaultIfEmpty(1).Min();
                                JArray tmdbEps = null;
                                if (aired.TryGetValue(targetSeason, out int maxAired) && maxAired > 0)
                                {
                                    try { tmdbEps = await KpUnified.TmdbSeasonEpisodes(resolvedTmdb, targetSeason, maxAired, "ru", HttpContext.RequestAborted).WaitAsync(TimeSpan.FromSeconds(2.5), HttpContext.RequestAborted); }
                                    catch (TimeoutException) { }
                                }
                                var mergedItem = BuildTmdbMergedItem(item, storedItem, card, name, aired, targetSeason, tmdbEps);
                                string bgName = resolvedTmdb > 0 && ProfileLibrary.Has("tv", resolvedTmdb, "my") ? null : name;
                                StartBackgroundCatalogRead(item, bgName, selected);
                                return await CachedItem(mergedItem, null, refreshPending: true, tmdbHint: resolvedTmdb);
                            }
                        }
                    }
                    string reqName = requestedTmdbId > 0 && ProfileLibrary.Has("tv", requestedTmdbId, "my") ? null : name;
                    var (code, body) = await KpBrowser.ReadCaptureCatalog(item, serial,
                        reqName is { Length: > 0 and <= 160 } ? reqName : null, selected, HttpContext.RequestAborted);
                    if (code == 200 && body["item"] is JObject capItem)
                    {
                        KpItemStore.RememberCaptureItem(capItem);
                        AltsController.InvalidateKp();
                        if (HomeMedia.Profiles.Enabled)
                            return await ItemResult((JObject)body.DeepClone(), null, code, "application/json; charset=utf-8", cachedOnly: true, tmdbHint: requestedTmdbId);
                    }
                    if (code == 429 && body["retry_after"]?.Type == JTokenType.Integer)
                        Response.Headers["Retry-After"] = body["retry_after"].ToString();
                    return Json(body, code);
                }
                catch (Exception error) when (error is HttpRequestException or OperationCanceledException or JsonException)
                {
                    return Json(new { error = "chrome_catalog_unavailable" }, 502);
                }
            }
            if (serial)
            {
                var seasons = KpBrowser.CaptureEpisodes.GroupBy(e => e.Season)
                    .Select(g => new { number = g.Key, episodes = g.Select(e => new { number = e.Episode }) });
                return Json(new { item = new { id = item, type = "serial", capture_card = true, seasons } });
            }
            return Json(new { item = new { id = item, type = "movie", capture_card = true, videos = new[] { new { number = 1 } } } });
        }
        if (KpBrowser.CaptureEnabled) return ChromeSessionRequired();

        if(HomeMedia.Profiles.Enabled && (HttpMethods.IsPost(Request.Method)||path.StartsWith("watching")||path.StartsWith("bookmarks")))return Json(new{error="use_local_profile_library"},403);
        string first = path.Split('/')[0];
        if (!AllowedApi.Contains(first))
            return Json(new { error = "forbidden_path" }, 403);

        string prof = Prof();
        string tok = await KpStore.Token(prof);
        if (tok == null)
            return Json(new { error = "not_authorized", profile = prof }, 401);

        bool itemGet = HttpMethods.IsGet(Request.Method) && System.Text.RegularExpressions.Regex.IsMatch(path, @"^items/\d+$");
        bool refresh = Request.Query["fresh"].FirstOrDefault() == "1";
        long itemId = 0;
        if (itemGet && (!long.TryParse(path.AsSpan("items/".Length), out itemId) || itemId <= 0))
            return Json(new { error = "bad_item_id" }, 400);
        var stored = itemGet && !refresh ? KpItemStore.Get(itemId) : null;
        if (itemGet && !refresh)
        {
            if (stored != null)
            {
                try
                {
                    var check = KinoListWork<bool?>.Start($"kp-card-seasons:{HomeDb.SandboxId}:{itemId}", () => KpItemStore.CheckTmdbSeasons(stored, itemId));
                    bool? behind = await check.WaitAsync(TimeSpan.FromSeconds(2), HttpContext.RequestAborted);
                    if (behind != true)
                        return await CachedItem(stored, tok, refreshPending: !behind.HasValue);
                }
                catch (TimeoutException) { return await CachedItem(stored, tok, refreshPending: true); }
            }
        }
        var kept = Request.Query.Where(p => p.Key != "fresh" && p.Key != "catalog_title" && p.Key != "catalog_season").SelectMany(p => p.Value.Select(v => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(v ?? "")));
        string qs = string.Join("&", kept);
        string url = $"{KpStore.Api}/v1/{path}" + (qs.Length == 0 ? "" : "?" + qs);
        string reqBody = null;
        string reqType = null;
        if (HttpMethods.IsPost(Request.Method))
        {
            using var sr = new StreamReader(Request.Body, Encoding.UTF8);
            reqBody = await sr.ReadToEndAsync();
            reqType = Request.ContentType;
        }

        var method = new HttpMethod(Request.Method);
        async Task<(int, string, string)> Send(string token)
        {
            HttpContent body = reqBody == null ? null : new StringContent(reqBody, Encoding.UTF8, (reqType ?? "application/x-www-form-urlencoded").Split(';')[0]);
            var (code, text) = await KpStore.Send(method, url, token, body, prof);
            return (code, text, "application/json; charset=utf-8");
        }

        try
        {
            var (code, body, ctype) = itemGet
                ? await KinoListWork<(int, string, string)>.Start($"kp-card:{HomeDb.SandboxId}:{prof}:{KpBrowser.CatalogDevice(prof, method, url)}:{url}", () => Send(tok))
                    .WaitAsync(TimeSpan.FromSeconds(8), HttpContext.RequestAborted)
                : await Send(tok);
            if (code == 401)
            {
                string fresh = await KpStore.Token(prof, force: true);
                if (fresh == null) return Json(new { error = "not_authorized", profile = prof }, 401);
                if (!itemGet || fresh != tok) (code, body, ctype) = await Send(fresh);
            }
            if (itemGet && code == 200)
            {
                KpItemStore.Remember(body);
                _ = KinoListWork<bool>.Start($"kp-card-asked:{HomeDb.SandboxId}:{prof}:{itemId}", async () =>
                {
                    await KpItemStore.MarkAsked(itemId);
                    return true;
                });
            }
            if (stored != null && (code == 409 || code >= 500)) return await CachedItem(stored, tok, refreshPending: true);

            if(HomeMedia.Profiles.Enabled && code==200){
                var payload=JObject.Parse(body);
                return await ItemResult(payload, tok, code, ctype);
            }
            return new ContentResult { Content = body, ContentType = ctype ?? "application/json; charset=utf-8", StatusCode = code };
        }
        catch (TimeoutException) when (itemGet)
        {
            if (stored != null) return await CachedItem(stored, tok, refreshPending: true);
            return Json(new { error = "kinopub_card_timeout" }, 504);
        }
        catch (HttpRequestException) when (stored != null)
        {
            return await CachedItem(stored, tok, refreshPending: true);
        }
        catch (Exception ex)
        {
            return Json(new { error = "unreachable", message = ex.GetType().Name }, 502);
        }
    }

    static readonly ConcurrentDictionary<(long item, int season), byte> bgCatalogInFlight = new();
    static readonly ConcurrentDictionary<(long item, int season), long> bgCatalogAt = new();

    static void AnnotateAiredCounts(JObject item, Dictionary<int, int> aired)
    {
        if (item?["seasons"] is not JArray seasons || aired == null) return;
        foreach (var se in seasons.Children<JObject>())
        {
            int sn = (int?)se["number"] ?? 0;
            if (sn > 0 && aired.TryGetValue(sn, out int cnt) && cnt > 0 && (se["episodes"] is not JArray eps || eps.Count == 0))
                se["episode_count"] = cnt;
        }
    }

    static JObject BuildTmdbMergedItem(long kpId, JObject stored, JObject card, string reqName, Dictionary<int, int> aired, int targetSeason, JArray tmdbEps)
    {
        var item = stored != null
            ? (JObject)stored.DeepClone()
            : new JObject
            {
                ["id"] = kpId,
                ["type"] = "serial",
                ["capture_card"] = true,
                ["title"] = (string)card?["name"] ?? reqName ?? "",
                ["voices_state"] = "pending_playback"
            };
        var storedSeasons = (stored?["seasons"] as JArray)?.Children<JObject>()
            .Where(s => (int?)s["number"] > 0)
            .GroupBy(s => (int)s["number"]).ToDictionary(g => g.Key, g => g.First())
            ?? new Dictionary<int, JObject>();
        var allNums = storedSeasons.Keys.Union(aired.Keys.Where(k => k > 0)).OrderBy(k => k).ToList();
        long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var mergedSeasons = new JArray();
        foreach (int sn in allNums)
        {
            storedSeasons.TryGetValue(sn, out var ex);
            var se = ex != null ? (JObject)ex.DeepClone() : new JObject { ["number"] = sn, ["episodes"] = new JArray() };
            aired.TryGetValue(sn, out int airedCnt);
            if (sn == targetSeason && airedCnt > 0)
            {
                var exByNum = (ex?["episodes"] as JArray)?.Children<JObject>()
                    .Where(e => (int?)e["number"] > 0)
                    .GroupBy(e => (int)e["number"]).ToDictionary(g => g.Key, g => g.First())
                    ?? new Dictionary<int, JObject>();
                long scannedAt = (long?)ex?["kp_scanned_at"] ?? 0;
                bool freshScan = scannedAt > 0 && (nowSec - scannedAt) < 900;
                var epsList = new JArray();
                var tmdbMap = (tmdbEps?.Children<JObject>() ?? Enumerable.Empty<JObject>())
                    .Where(e => (int?)e["number"] > 0)
                    .GroupBy(e => (int)e["number"]).ToDictionary(g => g.Key, g => g.First());
                int maxNum = Math.Max(airedCnt, exByNum.Keys.DefaultIfEmpty(0).Max());
                for (int n = 1; n <= maxNum; n++)
                {
                    bool inKp = exByNum.TryGetValue(n, out var kpEp);
                    tmdbMap.TryGetValue(n, out var tmEp);
                    if (!inKp && tmEp == null && n > airedCnt) continue;
                    string title = (string)kpEp?["title"] ?? (string)tmEp?["title"] ?? $"Серия {n}";
                    string kpStatus = inKp ? "ok" : "unverified";
                    if (!inKp && freshScan)
                    {
                        string airDate = (string)tmEp?["air_date"];
                        if (!string.IsNullOrEmpty(airDate) && DateTimeOffset.TryParse(airDate, out var ad)
                            && (DateTimeOffset.UtcNow - ad).TotalHours >= 24)
                            kpStatus = "missing";
                    }
                    var epObj = kpEp != null ? (JObject)kpEp.DeepClone() : new JObject { ["number"] = n, ["title"] = title };
                    epObj["title"] = title;
                    epObj["kp_status"] = kpStatus;
                    epsList.Add(epObj);
                }
                se["episodes"] = epsList;
                se["episode_count"] = epsList.Count;
            }
            else
            {
                int exCnt = se["episodes"] is JArray ee ? ee.Count : 0;
                if (exCnt > 0) se["episode_count"] = exCnt;
                else if (airedCnt > 0) se["episode_count"] = airedCnt;
            }
            mergedSeasons.Add(se);
        }
        item["seasons"] = mergedSeasons;
        return item;
    }

    static readonly object bgScanLock = new();

    public static bool IsBackgroundCatalogInFlight(long item, int season = 0)
    {
        if (season > 0) return bgCatalogInFlight.ContainsKey((item, season));
        foreach (var k in bgCatalogInFlight.Keys) if (k.item == item) return true;
        return false;
    }

    public static bool CanStartAutoScan(long item, int season, long cooldownSeconds = 3600)
    {
        if (KpPassiveSurf.IsKillSwitched) return false;
        string raw = HomeDb.Get($"kp_scan_attempt:{item}:{season}");
        if (long.TryParse(raw, out long prevSec))
        {
            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (nowSec - prevSec < cooldownSeconds) return false;
        }
        return true;
    }

    public static void RecordAutoScanAttempt(long item, int season)
    {
        HomeDb.Set($"kp_scan_attempt:{item}:{season}", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString());
    }

    static void StartBackgroundCatalogRead(long item, string name, int selected)
        => TryStartBackgroundCatalogRead(item, name, selected, cooldownSeconds: 30, respectCooldown: false);

    public static bool TryStartBackgroundCatalogRead(long item, string name, int selected, long cooldownSeconds = 3600, bool respectCooldown = true)
    {
        var key = (item, selected);
        lock (bgScanLock)
        {
            var (busySlots, _) = SnapshotCatalogSlotActivity();
            var totalSlots = KpBrowser.CaptureSlots().Count();
            if (totalSlots > 0 && busySlots.Count >= totalSlots) return false;
            if (bgCatalogInFlight.ContainsKey(key)) return false;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (bgCatalogAt.TryGetValue(key, out long lastMs) && nowMs - lastMs < 30_000) return false;
            if (respectCooldown && !CanStartAutoScan(item, selected, cooldownSeconds)) return false;
            if (!bgCatalogInFlight.TryAdd(key, 1)) return false;
            bgCatalogAt[key] = nowMs;
            if (bgCatalogAt.Count > 256)
                foreach (var kv in bgCatalogAt.ToArray())
                    if (nowMs - kv.Value > 120_000) bgCatalogAt.TryRemove(kv.Key, out _);
        }
        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            bool recorded = false;
            try
            {
                string cleanName = name is { Length: > 0 and <= 160 } ? name : null;
                while (!cts.IsCancellationRequested)
                {
                    var (code, body) = await KpBrowser.ReadCaptureCatalog(item, true, cleanName, selected, cts.Token);
                    if (!recorded && code is 200 or 202 or 404)
                    {
                        RecordAutoScanAttempt(item, selected);
                        recorded = true;
                    }
                    if (code is 401 or 403 or 429)
                    {
                        KpPassiveSurf.TriggerKillSwitch($"catalog_{code}");
                        break;
                    }
                    if (code == 202)
                    {
                        await Task.Delay(3000, cts.Token);
                        continue;
                    }
                    if (code == 200 && body["item"] is JObject capItem)
                    {
                        KpItemStore.RememberCaptureItem(capItem);
                        AltsController.InvalidateKp();
                    }
                    break;
                }
            }
            catch { }
            finally { bgCatalogInFlight.TryRemove(key, out _); }
        });
        return true;
    }

    Task<ActionResult> CachedItem(JObject item, string token, bool refreshPending = false, long tmdbHint = 0)
        => ItemResult(new JObject { ["status"] = 200, ["item"] = item, ["refresh_pending"] = refreshPending }, token, cachedOnly: true, tmdbHint: tmdbHint);

    async Task<ActionResult> ItemResult(JObject payload, string tok, int code = 200, string ctype = null, bool cachedOnly = false, long tmdbHint = 0)
    {
        payload = (JObject)payload.DeepClone();
        if(HomeMedia.Profiles.Enabled && payload["item"] is JObject item){
                long kpId = (long?)item["id"] ?? 0;
                var card = KpMap.CardForKp(kpId);
                if (card == null && !cachedOnly)
                {
                    try { card = await KpMap.ToTmdbCard(item, tok).WaitAsync(TimeSpan.FromSeconds(2), HttpContext.RequestAborted); }
                    catch (TimeoutException) { }
                }
                if(HomeMedia.Profiles.Current?.Child==true&&(card==null||!await ProfilePolicy.Allows(card)))return Json(new{error="parental_blocked"},403);
                var watched=await KpUnified.WatchedSets();long tid=(long?)card?["id"]??tmdbHint;watched.TryGetValue(tid,out var seen);
                void Personal(JToken value,int season=0){if(value is JObject obj){int sn=(int?)obj["number"]??season;
                    if(obj["seasons"] is JArray ss)foreach(var se in ss.Children<JObject>()){
                        Personal(se,(int?)se["number"]??0);
                        int sNum=(int?)se["number"]??0;
                        var eps=se["episodes"] as JArray;
                        int total=(eps!=null&&eps.Count>0)?eps.Count:(int?)se["episode_count"]??0;
                        se["episode_count"]=total;
                        int wCount=(eps!=null&&eps.Count>0)
                            ?eps.Children<JObject>().Count(e=>(int?)e["watched"]==1)
                            :(seen!=null&&sNum>0&&total>0?seen.Count(x=>x.Item1==sNum&&x.Item2>=1&&x.Item2<=total):0);
                        se["watched_count"]=wCount;
                    }
                    if(obj["episodes"] is JArray es)foreach(var ep in es.Children<JObject>()){int en=(int?)ep["number"]??0;bool done=seen?.Contains((sn,en))==true;ep["watched"]=done?1:0;ep["watching"]=new JObject{["status"]=done?1:0,["time"]=0};}
                    if(obj["videos"] is JArray vs)foreach(var v in vs.Children<JObject>()){v["watched"]=0;v["watching"]=new JObject{["status"]=0,["time"]=0};}
                    obj["watched"]=0;obj["watching"]=new JObject{["status"]=0,["time"]=0};
                }}
                Personal(item);item["profile_watched"]=true;if(card!=null){item["subscribed"]=ProfileLibrary.Has(CardKind.Media(card),tid);item["home_kind"]=CardKind.Kind(card);}
        }
        return new ContentResult { Content = payload.ToString(Formatting.None), ContentType = ctype ?? "application/json; charset=utf-8", StatusCode = code };
    }
}
