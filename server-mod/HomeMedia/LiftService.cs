using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

public sealed class LiftService
{
    readonly LiftApiClient client;
    readonly string mediaUserAgent;

    public LiftService(LiftApiClient client, string mediaUserAgent)
    {
        this.client = client;
        this.mediaUserAgent = mediaUserAgent;
    }

    public static async Task Require(LiftTarget target)
    {
        if (Profiles.Current == null) throw new UnauthorizedAccessException("session_required");
        if (HomeDb.Get("module_lift") != "1" || !ProfilePolicy.SourceEnabled("lift"))
            throw new InvalidOperationException("source_disabled");
        if (target.IsDirect)
        {
            if (Profiles.Current.Child) throw new UnauthorizedAccessException("parental_blocked");
            return;
        }
        var card = await KpMap.TmdbCard(target.Media, target.Tmdb);
        if (card == null || !await ProfilePolicy.Allows(card))
            throw new UnauthorizedAccessException("parental_blocked");
    }

    public Task<JObject> Resolve(LiftTarget target, string voiceName, string expectedRevision, CancellationToken ct)
        => Resolve(target, voiceName, expectedRevision, 0, ct);

    public Task<JObject> Resolve(LiftTarget target, string voiceName, string expectedRevision, int maxHeight, CancellationToken ct)
        => Resolve(target, voiceName, expectedRevision, maxHeight, true, ct);

    public async Task<JObject> Resolve(LiftTarget target, string voiceName, string expectedRevision, int maxHeight, bool vp9Hw, CancellationToken ct)
    {
        await Require(target);
        ct.ThrowIfCancellationRequested();

        var binding = LiftBindings.ResolveBinding(target);
        if (binding == null)
        {
            await LiftMatcher.EnsureMatchedAsync(client, target.Media, target.Tmdb, ct);
            binding = LiftBindings.ResolveBinding(target) ?? throw new InvalidOperationException("lift_binding_required");
        }
        if (!string.IsNullOrEmpty(expectedRevision) && expectedRevision != (string)binding["revision"])
            throw new InvalidOperationException("lift_binding_changed");

        long itemId = (long)binding["item"];
        var playlist = await client.Playlist(itemId, ct);
        LiftPlaylistCache.Put(itemId, playlist);

        var entry = LiftPlaylist.Select(playlist, (bool)binding["movie"], (int)binding["provider_season"], (int)binding["provider_episode"]);
        var videoDomains = LiftApiClient.ExtractVideoDomains(playlist);
        var card = target.IsDirect ? null : await KpMap.TmdbCard(target.Media, target.Tmdb);
        string origLang = (string)card?["original_language"];

        JObject d;
        try
        {
            d = await LiftStreamPolicy.DescribeAsync(client, entry, videoDomains, maxHeight, origLang, vp9Hw, ct);
        }
        catch (LiftQualityFilteredException ex)
        {
            if (ex.RawMaxHeight > 0 && LiftPlaylistCache.RecordQualityHeight(itemId, ex.RawMaxHeight) && !target.IsDirect)
                AltsController.InvalidateLift(target.Media, target.Tmdb);
            throw;
        }
        if (LiftPlaylistCache.RecordQualityHeight(itemId, (int?)d["raw_max_height"] ?? (int?)d["quality_height"] ?? 0) && !target.IsDirect)
            AltsController.InvalidateLift(target.Media, target.Tmdb);
        var voices = d["voices"] as JArray;
        if (voices == null || voices.Count == 0)
            throw new InvalidDataException("lift_audio_mapping_unverified");

        JObject selected = null;
        if (!string.IsNullOrWhiteSpace(voiceName))
        {
            var hits = voices.Children<JObject>().Where(v => (string)v["name"] == voiceName).ToArray();
            if (hits.Length == 1) selected = hits[0];
            else if (!string.IsNullOrEmpty(expectedRevision))
                throw new InvalidDataException("lift_voice_unavailable_or_ambiguous");
        }
        if (selected == null)
        {
            var saved = LastPlayStore.GetForRead(target.Card);
            string savedVoice = (string)saved?["voice_name"];
            if (!string.IsNullOrWhiteSpace(savedVoice))
                selected = voices.Children<JObject>().FirstOrDefault(v => (string)v["name"] == savedVoice);
        }
        selected ??= (JObject)voices[0];
        d["selected_voice"] = selected.DeepClone();

        d["identity"] = target.Identity;
        d["card"] = target.Card;
        d["hash"] = LiftBindings.ProgressHash(target);
        d["profile_id"] = Profiles.CurrentId;
        d["item"] = binding["item"].DeepClone();
        d["edition"] = binding["edition"].DeepClone();
        d["binding_revision"] = binding["revision"].DeepClone();
        d["season"] = target.Season;
        d["episode"] = target.Episode;
        d["title"] = entry["title"] ?? playlist["title"];
        d["headers"] = new JObject { ["User-Agent"] = mediaUserAgent };
        d["now"] = HomeDb.Now();
        return d;
    }

    public static JObject PositionContext(LiftTarget target, string revision)
    {
        var b = LiftBindings.ResolveBinding(target);
        if (b == null || (string)b["revision"] != revision)
            throw new InvalidOperationException("lift_binding_changed");
        var old = LastPlayStore.GetForRead(target.Card);
        bool same = old != null && (string)old["id"] == target.Identity && (string)old["src"] == "lift"
            && (string)old["edition"] == (string)b["edition"] && (string)old["item"] == b["item"].ToString();
        return new JObject { ["compatible"] = same, ["edition"] = b["edition"].DeepClone() };
    }
}
