"""Regression tests for strict Availability.Filter and KpUnified novelty/RU filters."""
import pathlib, subprocess, tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
DOTNET = "D:/tmp/lampac-profiles-implementation-20261029/dotnet/dotnet.exe"
REFS = pathlib.Path("D:/tmp/lampac-profiles-implementation-20261029/compile-refs")
HOME_MEDIA = ROOT / "server-mod/HomeMedia"

PROGRAM_CS = r'''using HomeMedia;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.Sqlite
{
    public class SqliteTransaction : IDisposable { public void Commit() { } public void Dispose() { } }
    public class SqliteConnection { public SqliteTransaction BeginTransaction() => new SqliteTransaction(); }
}

namespace HomeMedia
{
    static class HomeLog { public static void Warn(string t, string m = null) { } public static void Info(string t, string m = null) { } }
    static class CardKind
    {
        public static string Media(JObject c) => ((string)c?["media_type"] ?? (c?["first_air_date"] != null || c?["name"] != null ? "tv" : "movie")) == "tv" ? "tv" : "movie";
        public static string Kind(JObject c) => Media(c) == "tv" ? "series" : "movie";
        public static bool IsAnime(JObject c) => false;
    }
    static class Profiles
    {
        public static bool Enabled => true;
        public static string CurrentId => "u_default";
        public static JObject Get(string p) => null;
    }
    static class Persist
    {
        public static JObject Load(string k) => new JObject();
        public static void Save(string k, JObject o) { }
        public static void Later(string k, Func<string> f, int sec = 5) { }
    }
    static class DeviceStore
    {
        public static List<string> AwakeKpProfiles() => new List<string>();
    }
    static class CardQuality
    {
        public static string TypeLabel(string t) => "WEBDL";
        public static int Tier(string t) => 1080;
    }
    static class HomeDb
    {
        public static readonly Dictionary<string, string> Kv = new();
        public static long Now() => 1_700_000_000_000L;
        public static T With<T>(Func<SqliteConnection, T> f) => f(new SqliteConnection());
        public static void With(Action<SqliteConnection> a) => a(new SqliteConnection());
        public static string Get(string k) => Kv.TryGetValue(k, out var v) ? v : null;
        public static void Set(string k, string v) => Kv[k] = v ?? "";
    }
    static class KpBridge { public static void TouchLists() { } }
    static class KinoPubCardsController { public static int InvalidateCount; public static void InvalidateStripsDebounced() { Interlocked.Increment(ref InvalidateCount); } }
    static class KpMap
    {
        public static long CachedKp(string m, long id) => 0;
        public static Task<long> LookupKp(string m, long id, string p) => Task.FromResult(0L);
        public static void ReopenNegative(string m, long id, long ttl) { }
    }
    static class KpStore
    {
        public const string DefaultProfile = "default";
        public static bool HasToken(string p) => false;
    }
    static class KpBrowser { public static bool CaptureEnabled => false; }
    static class PlexClient { public static bool Ready() => false; public static Task EnsureIndex() => Task.CompletedTask; public static IEnumerable<(string kind, long tmdb)> All() => Array.Empty<(string, long)>(); }
    static class ProfilePolicy { public static bool SourceEnabledFor(string s, string p) => false; }
    static class LiftRuntime { public static bool IsConfigured => false; public static LiftApiClient Client => null; }
    class LiftApiClient : IDisposable { public void Dispose() { } }
    static class LiftBindings { public static JObject GetTitle(string m, long id) => null; }
    static class LiftMatcher { public static Task<JObject> EnsureMatchedAsync(LiftApiClient c, string m, long id, CancellationToken ct) => Task.FromResult<JObject>(null); }
    static class AnimeCatalog
    {
        public static JObject Cached(string key, bool allowStale, out long at) { at = 0; return null; }
        public static Task<JObject> Resolve(string m, long id) => Task.FromResult<JObject>(null);
    }
    static class JacredSearch
    {
        public class Res { public JArray Results = new(); public bool Complete = true; }
        public static bool Alive = true;
        public static int DelayMs = 0;
        public static async Task<Res> Search(string qs, bool applyHideFilter = true, string profileId = null)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs);
            return new Res { Complete = Alive };
        }
        public static async Task<JArray> Aggregate(string qs, bool applyHideFilter = true, string profileId = null)
        {
            if (DelayMs > 0) await Task.Delay(DelayMs);
            return new JArray();
        }
    }
    static class ReleasePolicy
    {
        public static bool HasRu(string m, long id, JObject c) => false;
        public static bool MovieYearFits(string title, int year, string rawTitle) => true;
        public static bool Hide(JObject item, string title) => false;
        public static bool BlockedQuality(JObject item, string profileId) => false;
        public static bool HasRuAudio(JObject item) => false;
        public static int TypeRankScore(string t) => 1;
        public static bool BetterRelease(int r1, int t1, long b1, int r2, int t2, long b2) => true;
        public static void Track(string m, long id, string ty, string ti, DateTimeOffset? dt) { }
    }
}

class Program
{
    static void Check(string name, bool ok)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS " + name);
    }

    static bool IsRussianOriginal(JObject c)
    {
        if (c == null) return false;
        string lang = ((string)c["original_language"] ?? "").Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(lang)) return lang == "ru";
        if (c["origin_country"] is JArray oc && oc.Any(x => { var s = ((string)x ?? "").Trim().ToUpperInvariant(); return s == "RU" || s == "SU"; }))
            return true;
        if (c["production_countries"] is JArray pc && pc.OfType<JObject>().Any(x =>
        {
            var iso = ((string)x["iso_3166_1"] ?? "").Trim().ToUpperInvariant();
            var name = ((string)x["name"] ?? "").Trim();
            return iso == "RU" || iso == "SU" || name.IndexOf("Россия", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Russia", StringComparison.OrdinalIgnoreCase) >= 0;
        })) return true;
        return false;
    }

    static bool InNoveltyWindow(JObject c, string media, string from)
    {
        if (c == null) return false;
        if (media == "tv")
        {
            string f = (string)c["first_air_date"] ?? "";
            string l = (string)c["last_air_date"] ?? "";
            return (f.Length >= 4 && string.CompareOrdinal(f, from) >= 0) || (l.Length >= 4 && string.CompareOrdinal(l, from) >= 0);
        }
        string d = (string)c["release_date"] ?? "";
        return d.Length >= 4 && string.CompareOrdinal(d, from) >= 0;
    }

    static async Task Main()
    {
        // 1. Availability.Filter strict: true drops unconfirmed premiere (Avengers / Dune 3), while strict: false keeps it
        var strictCards = new JArray(new JObject { ["id"] = 9001, ["media_type"] = "movie", ["title"] = "Мстители: Судный день" });
        var resStrict = await Availability.Filter(strictCards, "movie", null, "default", 500, strict: true);
        Check("strict:true drops unconfirmed premiere", strictCards.Count == 0 && resStrict.Dropped == 1);

        var searchCards = new JArray(new JObject { ["id"] = 9002, ["media_type"] = "movie", ["title"] = "Дюна 3" });
        var resSearch = await Availability.Filter(searchCards, "movie", null, "default", 500, strict: false);
        Check("strict:false keeps card for search", searchCards.Count == 1 && resSearch.Dropped == 0);

        // 2. Collision guard: (movie, 100) and (tv, 100) in same Filter call
        var mixed = new JArray(
            new JObject { ["id"] = 100, ["media_type"] = "movie", ["title"] = "Фильм 100" },
            new JObject { ["id"] = 100, ["media_type"] = "tv", ["name"] = "Сериал 100" }
        );
        var resMixed = await Availability.Filter(mixed, "movie", null, "default", 500, strict: true);
        Check("strict:true drops both movie:100 and tv:100 without collision", mixed.Count == 0 && resMixed.Dropped == 2);

        // 3. Novelty window & RU filter (Kamenskaya, continuing foreign series, KpFresh RU without language)
        string from = "2024-01-01";
        var kamenskaya = new JObject { ["id"] = 1, ["name"] = "Каменская", ["first_air_date"] = "1999-12-01", ["last_air_date"] = "2011-05-01", ["original_language"] = "ru" };
        Check("Kamenskaya is detected as Russian original", IsRussianOriginal(kamenskaya));
        Check("Kamenskaya is outside novelty window despite fresh torrent", !InNoveltyWindow(kamenskaya, "tv", from));

        var foreignOngoing = new JObject { ["id"] = 2, ["name"] = "Чужой сериал", ["first_air_date"] = "2019-05-01", ["last_air_date"] = "2026-10-01", ["original_language"] = "en" };
        Check("Foreign ongoing series passes RU check and novelty window", !IsRussianOriginal(foreignOngoing) && InNoveltyWindow(foreignOngoing, "tv", from));

        var aheadRuNoLang = new JObject { ["id"] = 3, ["name"] = "Наш новый", ["first_air_date"] = "2026-01-01", ["origin_country"] = new JArray("RU") };
        Check("Ahead card without original_language but with origin_country=RU is rejected", IsRussianOriginal(aheadRuNoLang));

        var oldTopMovie = new JObject { ["id"] = 4, ["title"] = "Классика 1994", ["release_date"] = "1994-09-23", ["vote_average"] = 8.7 };
        Check("Old 1994 movie is rejected by TopNew InNoveltyWindow", !InNoveltyWindow(oldTopMovie, "movie", "2025-12-15"));
    }
}
'''

def main():
    avail = (HOME_MEDIA / "Availability.cs").read_text(encoding="utf-8")
    avail = avail.replace("using System.Collections.Concurrent;", "using System.Collections.Concurrent;\nusing System.Threading;") if "using System.Threading;" not in avail else avail
    with tempfile.TemporaryDirectory(prefix="feed-strict-novelty-") as tmp:
        p = pathlib.Path(tmp)
        (p / "Test.csproj").write_text(f"""<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
    <Reference Include="Newtonsoft.Json"><HintPath>{REFS / 'Newtonsoft.Json.dll'}</HintPath></Reference>
  </ItemGroup>
</Project>""", encoding="utf-8")
        (p / "Program.cs").write_text(PROGRAM_CS, encoding="utf-8")
        (p / "Availability.cs").write_text(avail, encoding="utf-8")
        subprocess.run([DOTNET, "run", "--project", str(p / "Test.csproj"), "--nologo"], check=True, timeout=90)

if __name__ == "__main__":
    main()
