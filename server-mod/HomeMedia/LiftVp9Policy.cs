using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

public static class LiftAudioPolicy
{
    static readonly Regex ReUkr = new(@"(?i)(?:^|[^a-zа-яё])(укр|ukr|ua)(?:$|[^a-zа-яё])|україн|украин|aniua", RegexOptions.Compiled);
    static readonly Regex ReOrig = new(@"(?i)(?:^|[^a-zа-яё])(original|orig|оригинал)(?:$|[^a-zа-яё])", RegexOptions.Compiled);
    static readonly Regex ReRusTag = new(@"(?i)(?:^|[^a-zа-яё])(rus|ru)(?:$|[^a-zа-яё])", RegexOptions.Compiled);
    static readonly Regex ReCyrillic = new(@"[а-яА-ЯёЁ]", RegexOptions.Compiled);

    public static bool IsUkrainian(string name, string lang)
    {
        string l = (lang ?? "").Trim().ToLowerInvariant();
        if (l is "uk" or "ukr" or "ua" || l.StartsWith("uk-", StringComparison.Ordinal)) return true;
        return !string.IsNullOrEmpty(name) && ReUkr.IsMatch(name);
    }

    public static bool IsOriginal(string name, string lang)
    {
        if (!string.IsNullOrEmpty(name) && ReOrig.IsMatch(name)) return true;
        string l = (lang ?? "").Trim().ToLowerInvariant();
        return l is "en" or "eng" or "ja" or "jpn" or "ko" or "kor" or "fr" or "fra" or "de" or "deu" or "es" or "spa";
    }

    public static bool IsRussian(string name, string lang)
    {
        if (IsUkrainian(name, lang)) return false;
        string l = (lang ?? "").Trim().ToLowerInvariant();
        if (l is "ru" or "rus" || l.StartsWith("ru", StringComparison.Ordinal)) return true;
        if (!string.IsNullOrEmpty(name) && (ReRusTag.IsMatch(name) || ReCyrillic.IsMatch(name))) return true;
        // На Lift русские студии озвучки (MovieDalen, Red Head Sound, TVShows, HDRezka Studio) часто без кириллицы и без lang
        if ((string.IsNullOrEmpty(l) || l == "und") && !string.IsNullOrWhiteSpace(name) && !IsOriginal(name, lang)) return true;
        return false;
    }

    public static List<JObject> FilterTracks(List<JObject> all, string originalLanguage = null)
    {
        if (all == null || all.Count == 0) return new List<JObject>();
        bool ruOrig = string.Equals(originalLanguage, "ru", StringComparison.OrdinalIgnoreCase);

        var russian = all.Where(v =>
        {
            string name = (string)v["name"] ?? "";
            string lang = (string)v["language"] ?? "";
            if (IsUkrainian(name, lang)) return false;
            if (!ruOrig && IsOriginal(name, lang)) return false;
            return IsRussian(name, lang);
        }).ToList();
        if (russian.Count > 0) return russian;

        var nonUkr = all.Where(v => !IsUkrainian((string)v["name"] ?? "", (string)v["language"] ?? "")).ToList();
        if (nonUkr.Count > 0) return nonUkr;

        return all;
    }
}

public sealed class LiftQualityFilteredException : Exception
{
    public int RawMaxHeight { get; }
    public LiftQualityFilteredException(int rawMaxHeight, string message = "no_stream_matching_quality") : base(message)
        => RawMaxHeight = rawMaxHeight;
}

public static class LiftVp9Policy
{
    public const int FixedHeight = 1080;

    public static int NormalizeMaxHeight(int maxHeight)
        => NormalizeMaxHeight(maxHeight, TorrentQuality.MinQualityHeight());

    public static int NormalizeMaxHeight(int maxHeight, int minHeight)
    {
        int cap;
        if (maxHeight <= 0 || maxHeight >= 2160) cap = 2160;
        else if (maxHeight <= 720) cap = 720;
        else if (maxHeight <= 1080) cap = 1080;
        else cap = 2160;
        if (minHeight > 0 && cap < minHeight) return 0;
        return cap;
    }

    public static int QualityClass(int width, int height)
    {
        if (width >= 3200 || height >= 2000) return 2160;
        if (width >= 2400 || height >= 1300) return 1440;
        if (width >= 1800 || height >= 1000) return 1080;
        if (width >= 1200 || height >= 700) return 720;
        return 480;
    }

    public static Uri Manifest(JObject item)
    {
        string raw = item?["streams"]?["dash_vp9"]?.Type == JTokenType.String
            ? (string)item["streams"]["dash_vp9"] : null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("lift_vp9_unavailable");
        return uri;
    }

    public static Uri HlsManifest(JObject item)
    {
        string raw = item?["streams"]?["hls"]?.Type == JTokenType.String
            ? (string)item["streams"]["hls"] : null;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("lift_hls_unavailable");
        return uri;
    }

    static string Attr(XElement rep, XElement adaptation, string name)
        => (string)rep.Attribute(name) ?? (string)adaptation.Attribute(name);

    public static JObject Describe(JObject item, string xml)
        => Describe(item, xml, FixedHeight, null);

    public static JObject Describe(JObject item, string xml, int maxHeight, string originalLanguage = null, int minHeight = -1)
    {
        var uri = Manifest(item);
        int minH = minHeight < 0 ? TorrentQuality.MinQualityHeight() : minHeight;
        int cap = NormalizeMaxHeight(maxHeight, minH);
        if (cap <= 0) throw new InvalidDataException("no_stream_matching_quality");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = 2 * 1024 * 1024
        };
        using var text = new StringReader(xml);
        using var reader = XmlReader.Create(text, settings);
        var doc = XDocument.Load(reader);
        if (doc.Root?.Name.LocalName != "MPD") throw new InvalidDataException("lift_not_mpd");

        var audioLangs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in doc.Descendants().Where(x => x.Name.LocalName == "AdaptationSet"))
        {
            string ct = (string)a.Attribute("contentType") ?? "";
            string mt = (string)a.Attribute("mimeType") ?? "";
            if (ct != "audio" && !mt.StartsWith("audio/", StringComparison.Ordinal)) continue;
            string lang = (string)a.Attribute("lang") ?? "";
            foreach (var r in a.Elements().Where(x => x.Name.LocalName == "Representation"))
            {
                string id = (string)r.Attribute("id");
                if (id != null && !audioLangs.ContainsKey(id))
                    audioLangs[id] = lang;
            }
        }

        var videos = new JArray();
        int rawMaxHeight = 0;
        foreach (var a in doc.Descendants().Where(x => x.Name.LocalName == "AdaptationSet"))
            foreach (var r in a.Elements().Where(x => x.Name.LocalName == "Representation"))
            {
                string codec = Attr(r, a, "codecs") ?? "";
                if (!codec.StartsWith("vp09", StringComparison.OrdinalIgnoreCase)
                    && !codec.StartsWith("vp9", StringComparison.OrdinalIgnoreCase)) continue;
                if (!int.TryParse(Attr(r, a, "width"), out int width)
                    || !int.TryParse(Attr(r, a, "height"), out int height)
                    || width <= 0 || height <= 0) continue;
                int qClass = QualityClass(width, height);
                if (qClass > rawMaxHeight) rawMaxHeight = qClass;
                if (qClass < minH || qClass > cap) continue;
                videos.Add(new JObject
                {
                    ["id"] = (string)r.Attribute("id"),
                    ["width"] = width,
                    ["height"] = height,
                    ["quality_class"] = qClass,
                    ["codecs"] = codec,
                    ["frame_rate"] = Attr(r, a, "frameRate"),
                    ["bandwidth"] = long.TryParse(Attr(r, a, "bandwidth"), out long b) ? b : 0
                });
            }

        var ordered = videos.Children<JObject>()
            .OrderByDescending(v => (int)v["quality_class"])
            .ThenByDescending(v => (long)v["bandwidth"])
            .ThenBy(v => (string)v["id"], StringComparer.Ordinal)
            .ToList();
        if (ordered.Count == 0)
        {
            if (minH > 0) throw new LiftQualityFilteredException(rawMaxHeight);
            throw new InvalidDataException(cap >= 1080 ? "lift_1080_unavailable" : "lift_vp9_unavailable");
        }

        int bestClass = (int)ordered[0]["quality_class"];
        string bestId = (string)ordered[0]["id"];
        if (string.IsNullOrEmpty(bestId) || ordered.Count(v => (string)v["id"] == bestId) != 1)
            throw new InvalidDataException("lift_video_mapping_ambiguous");
        var repArray = new JArray(ordered);

        var rawVoices = new List<JObject>();
        var audio = item["audio"] as JObject;
        if (audio != null)
        {
            var names = audio["names"] as JArray;
            var order = audio["order"] as JArray;
            var visible = audio["visible"] as JArray;
            if (names == null || order == null || names.Count != order.Count)
                throw new InvalidDataException("lift_invalid_audio_metadata");
            for (int i = 0; i < names.Count; i++)
            {
                if (names[i].Type != JTokenType.String || order[i].Type != JTokenType.Integer)
                    throw new InvalidDataException("lift_invalid_audio_metadata");
                if (visible != null && i < visible.Count && visible[i].Type == JTokenType.Boolean && !(bool)visible[i]) continue;
                string id = order[i].ToString();
                if (!audioLangs.TryGetValue(id, out string lang))
                    throw new InvalidDataException("lift_audio_mapping_unverified");
                if (rawVoices.Any(x => (string)x["representation_id"] == id))
                    throw new InvalidDataException("lift_duplicate_audio_order");
                rawVoices.Add(new JObject
                {
                    ["name"] = (string)names[i],
                    ["representation_id"] = id,
                    ["language"] = lang
                });
            }
        }
        var filtered = LiftAudioPolicy.FilterTracks(rawVoices, originalLanguage);

        return new JObject
        {
            ["source"] = "lift",
            ["protocol"] = "dash",
            ["codec"] = "vp9",
            ["mime"] = "application/dash+xml",
            ["video"] = uri.AbsoluteUri,
            ["quality_height"] = bestClass,
            ["raw_max_height"] = rawMaxHeight > 0 ? rawMaxHeight : bestClass,
            ["quality_fixed"] = false,
            ["representations"] = repArray,
            ["voices"] = new JArray(filtered)
        };
    }

    static readonly Regex ReHlsAttr = new(@"([A-Z0-9-]+)=(""[^""]*""|[^,]+)", RegexOptions.Compiled);

    static Dictionary<string, string> ParseAttrs(string line)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ReHlsAttr.Matches(line))
            d[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return d;
    }

    public static JObject DescribeHls(JObject item, string m3u8, int maxHeight = 2160, string originalLanguage = null, int minHeight = -1)
    {
        var uri = HlsManifest(item);
        int minH = minHeight < 0 ? TorrentQuality.MinQualityHeight() : minHeight;
        int cap = NormalizeMaxHeight(maxHeight, minH);
        if (cap <= 0) throw new InvalidDataException("no_stream_matching_quality");
        var variants = new List<JObject>();
        var hlsAudios = new List<(string hlsName, string lang)>();
        int rawMaxHeight = 0;

        string[] lines = m3u8.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
            {
                var attrs = ParseAttrs(line["#EXT-X-MEDIA:".Length..]);
                if (attrs.TryGetValue("TYPE", out var type) && type == "AUDIO"
                    && attrs.TryGetValue("NAME", out var name))
                {
                    attrs.TryGetValue("LANGUAGE", out var lang);
                    hlsAudios.Add((name, lang ?? ""));
                }
            }
            else if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
            {
                var attrs = ParseAttrs(line["#EXT-X-STREAM-INF:".Length..]);
                int w = 0, h = 0;
                if (attrs.TryGetValue("RESOLUTION", out var res))
                {
                    var parts = res.Split('x', 'X');
                    if (parts.Length == 2) { int.TryParse(parts[0], out w); int.TryParse(parts[1], out h); }
                }
                int qClass = (w > 0 && h > 0) ? QualityClass(w, h) : 0;
                if (qClass > rawMaxHeight) rawMaxHeight = qClass;
                if (qClass < minH || qClass > cap) continue;
                attrs.TryGetValue("BANDWIDTH", out var bwStr);
                long.TryParse(bwStr, out long bw);
                attrs.TryGetValue("CODECS", out var codecs);
                variants.Add(new JObject
                {
                    ["width"] = w,
                    ["height"] = h,
                    ["quality_class"] = qClass,
                    ["bandwidth"] = bw,
                    ["codecs"] = codecs ?? "avc1"
                });
            }
        }

        if (variants.Count == 0)
        {
            if (minH > 0) throw new LiftQualityFilteredException(rawMaxHeight);
            throw new InvalidDataException("lift_hls_no_variants");
        }
        int bestClass = variants.Max(v => (int)v["quality_class"]);

        var rawVoices = new List<JObject>();
        var audio = item["audio"] as JObject;
        if (audio?["names"] is JArray names && audio["order"] is JArray order && names.Count == order.Count)
        {
            var visible = audio["visible"] as JArray;
            for (int i = 0; i < names.Count; i++)
            {
                if (names[i].Type != JTokenType.String || order[i].Type != JTokenType.Integer) continue;
                if (visible != null && i < visible.Count && visible[i].Type == JTokenType.Boolean && !(bool)visible[i]) continue;
                int idx = (int)order[i];
                string hlsName = (idx >= 0 && idx < hlsAudios.Count) ? hlsAudios[idx].hlsName : null;
                string lang = (idx >= 0 && idx < hlsAudios.Count) ? hlsAudios[idx].lang : "";
                rawVoices.Add(new JObject
                {
                    ["name"] = (string)names[i],
                    ["hls_name"] = hlsName ?? "",
                    ["language"] = lang
                });
            }
        }
        else
        {
            foreach (var a in hlsAudios)
                rawVoices.Add(new JObject { ["name"] = a.hlsName, ["hls_name"] = a.hlsName, ["language"] = a.lang });
        }

        var filtered = LiftAudioPolicy.FilterTracks(rawVoices, originalLanguage);

        return new JObject
        {
            ["source"] = "lift",
            ["protocol"] = "hls",
            ["codec"] = "h264",
            ["mime"] = "application/x-mpegURL",
            ["video"] = uri.AbsoluteUri,
            ["quality_height"] = bestClass,
            ["raw_max_height"] = rawMaxHeight > 0 ? rawMaxHeight : bestClass,
            ["quality_fixed"] = false,
            ["representations"] = new JArray(variants.OrderByDescending(v => (long)v["bandwidth"])),
            ["voices"] = new JArray(filtered)
        };
    }
}

public static class LiftStreamPolicy
{
    public static Task<JObject> DescribeAsync(LiftApiClient client, JObject entry, IReadOnlySet<string> videoDomains,
        int maxHeight, string originalLanguage, CancellationToken ct)
        => DescribeAsync(client, entry, videoDomains, maxHeight, originalLanguage, true, ct);

    public static async Task<JObject> DescribeAsync(LiftApiClient client, JObject entry, IReadOnlySet<string> videoDomains,
        int maxHeight, string originalLanguage, bool vp9Hw, CancellationToken ct)
    {
        int cap = LiftVp9Policy.NormalizeMaxHeight(maxHeight);
        if (cap <= 0) throw new InvalidDataException("no_stream_matching_quality");
        string dashUrl = entry?["streams"]?["dash_vp9"]?.Type == JTokenType.String ? (string)entry["streams"]["dash_vp9"] : null;
        string hlsUrl = entry?["streams"]?["hls"]?.Type == JTokenType.String ? (string)entry["streams"]["hls"] : null;

        if (vp9Hw && cap > 720 && !string.IsNullOrEmpty(dashUrl))
        {
            client.CheckMedia(dashUrl, videoDomains);
            try
            {
                string xml = await client.Mpd(dashUrl, ct, videoDomains);
                return LiftVp9Policy.Describe(entry, xml, cap, originalLanguage);
            }
            catch (Exception ex) when (ex is InvalidDataException or LiftQualityFilteredException && ex.Message is "lift_1080_unavailable" or "lift_vp9_unavailable" or "no_stream_matching_quality" && !string.IsNullOrEmpty(hlsUrl))
            {
                // Fall back to HLS only when VP9 lacks a suitable representation, never on security errors.
            }
        }

        if (!string.IsNullOrEmpty(hlsUrl))
        {
            client.CheckMedia(hlsUrl, videoDomains);
            string m3u8 = await client.HlsMaster(hlsUrl, ct, videoDomains);
            return LiftVp9Policy.DescribeHls(entry, m3u8, cap, originalLanguage);
        }

        if (!string.IsNullOrEmpty(dashUrl))
        {
            client.CheckMedia(dashUrl, videoDomains);
            string xml = await client.Mpd(dashUrl, ct, videoDomains);
            return LiftVp9Policy.Describe(entry, xml, cap, originalLanguage);
        }

        throw new InvalidDataException("lift_stream_unavailable");
    }
}
