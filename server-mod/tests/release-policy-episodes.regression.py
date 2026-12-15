"""Regression tests for ReleasePolicy episode parsing, studios, title/year/bounds guards, and v3->v4 migration."""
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
using System.Threading.Tasks;

namespace Microsoft.Data.Sqlite
{
    public class SqliteTransaction : IDisposable { public void Commit() { } public void Dispose() { } }
    public class SqliteConnection { public SqliteTransaction BeginTransaction() => new SqliteTransaction(); }
}

namespace HomeMedia
{
    static class Profiles
    {
        public static string CurrentId => "u_default";
        public static JObject Get(string p) => new JObject { ["settings"] = new JObject() };
    }
    static class HomeDb
    {
        public static readonly Dictionary<string, string> Kv = new();
        public static int ReleaseEpisodesCount = 5;
        public static long Now() => 1_700_000_000_000L;
        public static T With<T>(Func<SqliteConnection, T> f) => f(new SqliteConnection());
        public static void With(Action<SqliteConnection> a) => a(new SqliteConnection());
        public static string Get(string k) => Kv.TryGetValue(k, out var v) ? v : null;
        public static void Set(string k, string v) => Kv[k] = v ?? "";
        public static List<object[]> Query(SqliteConnection c, string sql, params (string, object)[] p) => new();
        public static int Exec(SqliteConnection c, string sql, params (string, object)[] p)
        {
            if (sql.Contains("DELETE FROM release_episodes")) ReleaseEpisodesCount = 0;
            return 1;
        }
    }
    static class CardQuality
    {
        public static int Tier(string t) => 1080;
        public static string TypeLabel(string t) => "WEBDL";
    }
    static class KpMap
    {
        public static Task<JObject> TmdbCard(string m, long id) => Task.FromResult<JObject>(null);
    }
    static class JacredSearch
    {
        public static Task<(JArray Results, bool Complete)> Search(string qs, bool applyHideFilter = false, string profileId = null)
            => Task.FromResult((new JArray(), true));
    }
}

class Program
{
    static void Check(string name, bool ok)
    {
        if (!ok) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS " + name);
    }

    static bool SetEq(List<(int s, int e)> actual, params (int s, int e)[] expected)
        => actual.Count == expected.Length && expected.All(x => actual.Contains(x));

    static void Main()
    {
        // 1. ParseEpisodes positive cases
        Check("Parse (2 сезон) [+6 серия] [Ultradox]", SetEq(ReleasePolicy.ParseEpisodes("Институт (2 сезон) [+6 серия] [Ultradox] [1080p]"), (2, 6)));
        Check("Parse (2 сезон) [1-6 из 8]", SetEq(ReleasePolicy.ParseEpisodes("Институт (2 сезон) [1-6 из 8]"), (2, 1), (2, 2), (2, 3), (2, 4), (2, 5), (2, 6)));
        Check("Parse (2 сезон: 1-6 из 8)", SetEq(ReleasePolicy.ParseEpisodes("Институт (2 сезон: 1-6 из 8)"), (2, 1), (2, 2), (2, 3), (2, 4), (2, 5), (2, 6)));
        Check("Parse 2 сезон / 1-6 серия", SetEq(ReleasePolicy.ParseEpisodes("Институт 2 сезон / 1-6 серия"), (2, 1), (2, 2), (2, 3), (2, 4), (2, 5), (2, 6)));
        Check("Parse 2 сезон, серия 6", SetEq(ReleasePolicy.ParseEpisodes("Институт 2 сезон, серия 6"), (2, 6)));
        Check("Parse Сезон 2 [+6 серия]", SetEq(ReleasePolicy.ParseEpisodes("Институт Сезон 2 [+6 серия]"), (2, 6)));
        Check("Parse (2 сезон) [1-5, +6 серия]", SetEq(ReleasePolicy.ParseEpisodes("Институт (2 сезон) [1-5, +6 серия]"), (2, 1), (2, 2), (2, 3), (2, 4), (2, 5), (2, 6)));
        Check("Parse The Institute 2025 S02E06", SetEq(ReleasePolicy.ParseEpisodes("The Institute 2025 S02E06 1080p WEB"), (2, 6)));

        // 2. ParseEpisodes negative cases
        Check("Negative Фильм (2025) [1080p]", ReleasePolicy.ParseEpisodes("Фильм (2025) [1080p]").Count == 0);
        Check("Negative 2 сезон [1080p]", ReleasePolicy.ParseEpisodes("Институт 2 сезон [1080p]").Count == 0);
        Check("Negative Сезон 2 (2025)", ReleasePolicy.ParseEpisodes("Институт Сезон 2 (2025)").Count == 0);
        Check("Negative 2 сезон 1-500 серии", ReleasePolicy.ParseEpisodes("Институт 2 сезон 1-500 серии").Count == 0);

        // 3. reRu & IsSubtitlesOnly
        Check("Ultradox has RU audio", ReleasePolicy.HasRuAudio(new JObject { ["Title"] = "Институт (2 сезон) [+6 серия] [Ultradox] [1080p]" }));
        Check("[+6 серия] [СТ] is subtitles only", ReleasePolicy.IsSubtitlesOnly("Институт (2 сезон) [+6 серия] [СТ]") && !ReleasePolicy.HasRuAudio(new JObject { ["Title"] = "Институт (2 сезон) [+6 серия] [СТ]" }));
        Check("[СТ] LostFilm is not subtitles only", !ReleasePolicy.IsSubtitlesOnly("Институт [СТ] [LostFilm]"));

        // 4. SeriesTitleFits
        Check("TitleFits Институт / The Institute", ReleasePolicy.SeriesTitleFits("Институт / The Institute (2 сезон) [+6 серия]", "Институт", "The Institute"));
        Check("TitleFits The.Institute.2025.S02E06", ReleasePolicy.SeriesTitleFits("The.Institute.2025.S02E06.1080p", "Институт", "The Institute"));
        Check("TitleFits 1923 (2 сезон)", ReleasePolicy.SeriesTitleFits("1923 (2 сезон) [1-4 серии]", "1923", "1923"));
        Check("TitleFits Институт - 2 сезон (1-6 из 8)", ReleasePolicy.SeriesTitleFits("Институт - 2 сезон (1-6 из 8)", "Институт", "The Institute"));
        Check("TitleFits Институт, 2 сезон [1-6 серии]", ReleasePolicy.SeriesTitleFits("Институт, 2 сезон [1-6 серии]", "Институт", "The Institute"));
        Check("TitleFits Бегущий по лезвию 2099 (1 сезон) [+8 серия]", ReleasePolicy.SeriesTitleFits("Бегущий по лезвию 2099 (1 сезон) [+8 серия] [Ultradox] [1080p]", "Бегущий по лезвию 2099", "Blade Runner 2099"));
        Check("TitleFits Blade Runner 2099 2026 [1080p]", ReleasePolicy.SeriesTitleFits("Бегуший по лезвию 2099 / Blade Runner 2099 2026 [1080p]", "Бегущий по лезвию 2099", "Blade Runner 2099"));
        Check("TitleFits Blade Runner 2099 (сезон 1, серии 1-8 из 8)", ReleasePolicy.SeriesTitleFits("Бегуший по лезвию 2099 / Blade Runner 2099 (2026) WEB-DL [H.265/2160p] (сезон 1, серии 1-8 из 8) LostFilm", "Бегущий по лезвию 2099", "Blade Runner 2099"));
        Check("TitleFits rejects Институт благородных девиц", !ReleasePolicy.SeriesTitleFits("Институт благородных девиц (4 сезон)", "Институт", "The Institute"));
        Check("TitleFits rejects Новый Институт", !ReleasePolicy.SeriesTitleFits("Новый Институт (1 сезон)", "Институт", "The Institute"));

        // 5. SeriesYearFits
        Check("YearFits rejects 2010-2011 for firstYear=2025", !ReleasePolicy.SeriesYearFits("Институт (2010-2011)", 2025));
        Check("YearFits allows undated", ReleasePolicy.SeriesYearFits("Институт (2 сезон) [+6 серия]", 2025));
        Check("YearFits ignores 1920x1080", ReleasePolicy.SeriesYearFits("Институт 1920x1080", 2025));
        Check("YearFits allows 2026", ReleasePolicy.SeriesYearFits("Институт (2026)", 2025));

        // 6. EpisodeWithinBounds
        var counts = new Dictionary<int, int> { { 1, 8 }, { 2, 8 } };
        Check("Bounds rejects S04E05", !ReleasePolicy.EpisodeWithinBounds(4, 5, counts));
        Check("Bounds allows S03E01", ReleasePolicy.EpisodeWithinBounds(3, 1, counts));
        Check("Bounds allows S02E09", ReleasePolicy.EpisodeWithinBounds(2, 9, counts));
        Check("Bounds rejects S02E11", !ReleasePolicy.EpisodeWithinBounds(2, 11, counts));
        Check("Bounds allows empty counts", ReleasePolicy.EpisodeWithinBounds(4, 5, new Dictionary<int, int>()));

        // 7. Migration v3 -> v4
        HomeDb.Kv["release_classifier_ver"] = "3";
        HomeDb.ReleaseEpisodesCount = 5;
        ReleaseIndexer.EnsureClassifierVersion();
        Check("Migration v3->v4 clears release_episodes and sets ver=4", HomeDb.ReleaseEpisodesCount == 0 && HomeDb.Get("release_classifier_ver") == "4");
        HomeDb.ReleaseEpisodesCount = 2;
        ReleaseIndexer.EnsureClassifierVersion();
        Check("Second EnsureClassifierVersion is no-op", HomeDb.ReleaseEpisodesCount == 2);
    }
}
'''

def main():
    with tempfile.TemporaryDirectory(prefix="release-policy-eps-") as tmp:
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
        (p / "ReleasePolicy.cs").write_text((HOME_MEDIA / "ReleasePolicy.cs").read_text(encoding="utf-8"), encoding="utf-8")
        subprocess.run([DOTNET, "run", "--project", str(p / "Test.csproj"), "--nologo"], check=True, timeout=90)

if __name__ == "__main__":
    main()
