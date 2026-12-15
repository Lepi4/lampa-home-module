"""Regression tests for Lift-only ProfileLibrary and LiftNoveltyRefresher."""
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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.Sqlite
{
    public class SqliteTransaction : IDisposable { public void Commit() { } public void Dispose() { } }
    public class SqliteConnection { public SqliteTransaction BeginTransaction() => new SqliteTransaction(); }
}

namespace HomeMedia
{
    static class HomeLog
    {
        public static void Warn(string tag, string msg = null) { }
        public static void Info(string tag, string msg = null) { }
    }
    static class SyncConfig
    {
        public static string Get(string k, string def = null) => def;
    }
    static class CardKind
    {
        public static string Media(JObject c) => ((string)c?["media_type"] ?? (c?["first_air_date"] != null || c?["name"] != null ? "tv" : "movie")) == "tv" ? "tv" : "movie";
    }
    static class KpUnified
    {
        public static string Media(string m) => string.Equals(m, "tv", StringComparison.OrdinalIgnoreCase) ? "tv" : "movie";
    }
    static class TlV2
    {
        public class Row { public string Id { get; set; } }
        public static string Hash(string id) => "123456";
        public static Row Get(SqliteConnection c, string id) => null;
    }
    static class KpMap
    {
        public static JObject NextTmdb = new JObject();
        public static Task<JObject> TmdbRaw(string path) => Task.FromResult(NextTmdb);
    }
    static class LiftMatcher
    {
        public static int ScoreCandidate(IReadOnlyList<string> tmdbTitles, int tmdbYear, string media, JObject cand)
        {
            var title = ((string)cand?["name"] ?? (string)cand?["origin_name"] ?? "").ToLowerInvariant();
            if (title.Contains("remake") || title.Contains("exact")) return 80;
            return 20;
        }
        public static bool IsCleanMatch(int score) => score >= 60;
        public static JObject LiftOnlyCard(JObject rawItem, string media) => new JObject
        {
            ["id"] = "lf_" + (long?)rawItem?["id"],
            ["lift_id"] = rawItem?["id"],
            ["media_type"] = media,
            ["lift_only"] = true,
            ["title"] = rawItem?["name"],
            ["name"] = rawItem?["name"]
        };
        public static Task<JObject> EnsureMatchedAsync(LiftApiClient client, string media, long tmdb, CancellationToken ct) => Task.FromResult<JObject>(null);
    }
    static class LiftPlaylistCache
    {
        public static JObject Get(long itemId, bool allowStale = false) => null;
        public static void Put(long itemId, JObject data) { }
    }
    static class LiftRuntime
    {
        public static bool IsConfigured => true;
        public static LiftApiClient Client => null;
    }
    static class Availability
    {
        public static bool HasRu(JObject item) => true;
    }
    static class Panel
    {
        public static bool Enabled(string k) => k == "module_lift";
    }
    static class ModInit
    {
        public static string TmdbGet(string path, CancellationToken ct) => "{}";
    }
    static class Profiles
    {
        public static bool Enabled => true;
        public static bool IsTest => false;
        public static string CurrentId => Current?.Profile ?? "u_default";
        public class Scope : IDisposable
        {
            public string Profile { get; }
            public bool Child { get; }
            public int MaxAge { get; }
            public Scope(string profile, bool isChild, int maxAge) { Profile = profile; Child = isChild; MaxAge = maxAge; }
            public void Dispose() { Current = null; }
        }
        public static Scope Current { get; set; }
        public static IDisposable Enter(Scope s) { var prev = Current; Current = s; return new Reset(prev); }
        class Reset : IDisposable { Scope _p; public Reset(Scope p) { _p = p; } public void Dispose() { Current = _p; } }
        public static List<object[]> Rows(SqliteConnection c, string sql, params (string, object)[] p) => HomeDb.Query(c, sql, p);
        public static int Exec(SqliteConnection c, string sql, params (string, object)[] p) => HomeDb.Exec(c, sql, p);
        public static string NewEvent() => Guid.NewGuid().ToString("N");
    }
    static class HomeDb
    {
        public class MembershipRow
        {
            public string ProfileId;
            public string ContentId;
            public string Collection;
            public long Active;
            public long At;
            public long Revision;
        }
        public static readonly Dictionary<string, string> Kv = new();
        public static readonly List<MembershipRow> Memberships = new();
        public static readonly Dictionary<string, string> ContentItems = new();
        public static readonly List<string> MirrorContentIds = new();
        static readonly SqliteConnection Db = new SqliteConnection();
        static long _now = 1_700_000_000_000L;
        public static long Now() => _now;
        public static T With<T>(Func<SqliteConnection, T> f) => f(Db);
        public static void With(Action<SqliteConnection> a) => a(Db);
        static object P((string, object)[] p, string k) => p.FirstOrDefault(x => x.Item1 == k).Item2;
        public static List<object[]> Query(SqliteConnection c, string sql, params (string, object)[] p)
        {
            var res = new List<object[]>();
            if (sql.Contains("FROM memberships WHERE profile_id=@p AND collection='my' AND active=1"))
            {
                string prof = (string)P(p, "@p");
                foreach (var m in Memberships.Where(x => x.ProfileId == prof && x.Collection == "my" && x.Active == 1))
                    res.Add(new object[] { m.ContentId, m.At });
            }
            else if (sql.Contains("SELECT 1 FROM memberships WHERE profile_id=@p AND content_id=@k AND collection=@c AND active=1"))
            {
                string prof = (string)P(p, "@p"), k = (string)P(p, "@k"), col = (string)P(p, "@c");
                foreach (var m in Memberships.Where(x => x.ProfileId == prof && x.ContentId == k && x.Collection == col && x.Active == 1))
                    res.Add(new object[] { 1L });
            }
            else if (sql.Contains("SELECT active FROM memberships WHERE profile_id=@p AND content_id=@k AND collection=@c"))
            {
                string prof = (string)P(p, "@p"), k = (string)P(p, "@k"), col = (string)P(p, "@c");
                foreach (var m in Memberships.Where(x => x.ProfileId == prof && x.ContentId == k && x.Collection == col))
                    res.Add(new object[] { m.Active });
            }
            else if (sql.Contains("FROM memberships m LEFT JOIN content_items ci"))
            {
                string prof = (string)P(p, "@p"), pref = ((string)P(p, "@pref") ?? "lift:%").TrimEnd('%');
                foreach (var m in Memberships.Where(x => x.ProfileId == prof && x.Collection == "my" && x.Active == 1 && x.ContentId.StartsWith(pref)).OrderByDescending(x => x.At))
                {
                    ContentItems.TryGetValue(m.ContentId, out var j);
                    res.Add(new object[] { m.ContentId, m.At, j });
                }
            }
            return res;
        }
        public static int Exec(SqliteConnection c, string sql, params (string, object)[] p)
        {
            if (sql.Contains("INSERT INTO content_items"))
            {
                string k = (string)P(p, "@k"), j = P(p, "@j") as string;
                if (!ContentItems.ContainsKey(k) || j != null) ContentItems[k] = j;
                return 1;
            }
            if (sql.Contains("INSERT OR IGNORE INTO content_items"))
            {
                string k = (string)P(p, "@k");
                if (!ContentItems.ContainsKey(k)) ContentItems[k] = null;
                return 1;
            }
            if (sql.Contains("INSERT INTO memberships"))
            {
                string prof = (string)P(p, "@p"), k = (string)P(p, "@k"), col = (string)P(p, "@c");
                long on = Convert.ToInt64(P(p, "@on")), at = Convert.ToInt64(P(p, "@at"));
                var row = Memberships.FirstOrDefault(x => x.ProfileId == prof && x.ContentId == k && x.Collection == col);
                if (row == null) Memberships.Add(new MembershipRow { ProfileId = prof, ContentId = k, Collection = col, Active = on, At = at, Revision = 1 });
                else { row.Active = on; row.At = at; row.Revision++; }
                return 1;
            }
            return 0;
        }
        public static string Get(string k) => Kv.TryGetValue(k, out var v) ? v : null;
        public static void Set(string k, string v) => Kv[k] = v ?? "";
    }
}

class FakeHandler : HttpMessageHandler
{
    public Queue<HttpResponseMessage> Responses = new();
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[]}") });
}

class Program
{
    static void Check(string name, bool ok)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS " + name);
    }

    static async Task Main()
    {
        // 1. ProfileLibrary: Child / MaxAge < 18 blocking + LiftOnlyAllowed
        using (Profiles.Enter(new Profiles.Scope("u_child", true, 18)))
            Check("Child profile blocks LiftOnlyAllowed", !ProfileLibrary.LiftOnlyAllowed());
        using (Profiles.Enter(new Profiles.Scope("u_teen", false, 16)))
            Check("MaxAge < 18 blocks LiftOnlyAllowed", !ProfileLibrary.LiftOnlyAllowed());
        using (Profiles.Enter(new Profiles.Scope("u_adult", false, 18)))
        {
            Check("Adult profile allows LiftOnlyAllowed", ProfileLibrary.LiftOnlyAllowed());

            // 2. TryParseTmdbKey rejects lift:* and accepts tmdb:movie:123
            Check("TryParseTmdbKey parses tmdb:movie:123", ProfileLibrary.TryParseTmdbKey("tmdb:movie:123", out var m1, out var id1) && m1 == "movie" && id1 == 123);
            Check("TryParseTmdbKey rejects lift:tv:999", !ProfileLibrary.TryParseTmdbKey("lift:tv:999", out _, out _));

            // 3. SetLift + MyLift persistence after LiftOnlyStore.Remove + zero leakage to My() and kp_mirror_state
            var card = new JObject { ["id"] = "lf_999", ["name"] = "Lift Exclusive Series", ["media_type"] = "tv", ["lift_only"] = true, ["lift_id"] = 999 };
            LiftOnlyStore.PutRange(new[] { card });
            Check("SetLift adds lift:tv:999", ProfileLibrary.SetLift("tv", 999, true, card));
            Check("HasLift returns true", ProfileLibrary.HasLift("tv", 999));
            LiftOnlyStore.Remove(999);
            var myLift = ProfileLibrary.MyLift("tv");
            Check("MyLift persists card JSON after LiftOnlyStore.Remove", myLift.Count == 1 && myLift[0].liftId == 999 && (string)myLift[0].card["name"] == "Lift Exclusive Series");
            Check("My() excludes lift:* items", ProfileLibrary.My().Count == 0);
            Check("Zero leakage into kp_mirror_state", HomeDb.MirrorContentIds.Count == 0);

            // Remove sets active=0 rather than deleting row
            Check("SetLift(false) removes from MyLift", ProfileLibrary.SetLift("tv", 999, false) && ProfileLibrary.MyLift("tv").Count == 0);
            var row = HomeDb.Memberships.FirstOrDefault(x => x.ContentId == "lift:tv:999");
            Check("SetLift(false) sets active=0", row != null && row.Active == 0);
        }

        // 4. LiftNoveltyRefresher: remake year guard
        var cand = new JObject { ["id"] = 500, ["name"] = "Remake", ["origin_name"] = "Remake", ["year"] = 2025 };
        var resSameYear = await LiftNoveltyRefresher.CheckCandidateInTmdbAsync(cand, "movie", CancellationToken.None, _ => Task.FromResult(JObject.Parse("{\"results\":[{\"id\":101,\"title\":\"Remake\",\"release_date\":\"2025-05-01\"}]}")));
        Check("TMDB match within +-1 year marks exists=true", resSameYear.exists && !resSameYear.error);
        var resOldRemake = await LiftNoveltyRefresher.CheckCandidateInTmdbAsync(cand, "movie", CancellationToken.None, _ => Task.FromResult(JObject.Parse("{\"results\":[{\"id\":102,\"title\":\"Remake\",\"release_date\":\"1995-05-01\"}]}")));
        Check("TMDB match from 1995 does NOT block 2025 remake", !resOldRemake.exists && !resOldRemake.error);

        // 5. LiftNoveltyRefresher: 429 exponential backoff 6h -> 24h -> 72h
        var fake = new FakeHandler();
        using var client = new LiftApiClient(new[] { new Uri("https://api.example/") }, new[] { "cdn.example" }, Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p")), "ua", fake);
        fake.Responses.Enqueue(new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("rate limit") });
        var d1 = await LiftNoveltyRefresher.RunCycleAsync(client, CancellationToken.None);
        Check("First 429 backs off for 6h", d1 == 6 * 3600_000L);
        fake.Responses.Enqueue(new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("rate limit") });
        var d2 = await LiftNoveltyRefresher.RunCycleAsync(client, CancellationToken.None);
        Check("Second 429 backs off for 24h", d2 == 24 * 3600_000L);
        fake.Responses.Enqueue(new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("rate limit") });
        var d3 = await LiftNoveltyRefresher.RunCycleAsync(client, CancellationToken.None);
        Check("Third 429 backs off for 72h", d3 == 72 * 3600_000L);

        // 6. LiftNoveltyRefresher: revalidation removes item from LiftOnlyStore once it appears in TMDB
        LiftOnlyStore.PutRange(new[] { new JObject { ["id"] = "lf_777", ["lift_id"] = 777, ["media_type"] = "movie", ["title"] = "Remake Gone", ["release_date"] = "2026-01-01" } });
        KpMap.NextTmdb = JObject.Parse("{\"results\":[{\"id\":7770,\"title\":\"Remake Gone\",\"release_date\":\"2026-05-01\"}]}");
        fake.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[]}") });
        if (DateTime.UtcNow.Month <= 4) fake.Responses.Enqueue(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"items\":[]}") });
        await LiftNoveltyRefresher.RunCycleAsync(client, CancellationToken.None);
        Check("Revalidation removes item from LiftOnlyStore once matched in TMDB", LiftOnlyStore.Get(777) == null);
    }
}
'''

def main():
    with tempfile.TemporaryDirectory(prefix="lift-novelty-lib-") as tmp:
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
        for name in ["ProfileLibrary.cs", "LiftPlanCore.cs", "LiftNoveltyRefresher.cs"]:
            (p / name).write_text((HOME_MEDIA / name).read_text(encoding="utf-8"), encoding="utf-8")
        subprocess.run([DOTNET, "run", "--project", str(p / "Test.csproj"), "--nologo"], check=True, timeout=90)

if __name__ == "__main__":
    main()
