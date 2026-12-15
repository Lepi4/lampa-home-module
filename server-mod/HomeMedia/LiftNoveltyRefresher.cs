using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class LiftNoveltyRefresher
{
    const string StatusKey = "lift_novelty_status_v1";
    const string TmdbExistsKey = "lift_tmdb_exists_v1";
    const long SevenDaysMs = 7L * 24 * 3600_000;
    const long ThirtyDaysMs = 30L * 24 * 3600_000;
    const long DayMs = 24L * 3600_000;

    static readonly object syncLock = new();
    static Timer timer;
    static CancellationTokenSource stopCts;
    static int running;

    public static void Start()
    {
        if (Profiles.IsTest) return;
        lock (syncLock)
        {
            if (timer != null) return;
            stopCts = new CancellationTokenSource();
            timer = new Timer(_ => _ = RunSafeAsync(stopCts.Token), null, TimeSpan.FromSeconds(90), Timeout.InfiniteTimeSpan);
        }
    }

    public static void Stop()
    {
        lock (syncLock)
        {
            try { stopCts?.Cancel(); } catch { }
            try { timer?.Dispose(); } catch { }
            timer = null;
            stopCts = null;
        }
    }

    static void ScheduleNext(long delayMs)
    {
        lock (syncLock)
        {
            if (timer == null || stopCts == null || stopCts.IsCancellationRequested) return;
            long clamped = Math.Max(60_000, delayMs);
            timer.Change(TimeSpan.FromMilliseconds(clamped), Timeout.InfiniteTimeSpan);
        }
    }

    static long DefaultIntervalWithJitterMs()
    {
        int jitterMin = Random.Shared.Next(-20, 21);
        return (6L * 3600 + jitterMin * 60L) * 1000L;
    }

    static async Task RunSafeAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref running, 1) != 0) return;
        long nextDelay = DefaultIntervalWithJitterMs();
        try
        {
            if (Profiles.IsTest || HomeDb.Get("module_lift") != "1" || !LiftRuntime.IsConfigured)
            {
                ScheduleNext(nextDelay);
                return;
            }
            var st = LoadJson(StatusKey);
            long now = HomeDb.Now();
            long backoffUntil = (long?)st["backoff_until"] ?? 0;
            if (backoffUntil > now)
            {
                ScheduleNext(backoffUntil - now);
                return;
            }
            nextDelay = await RunCycleAsync(LiftRuntime.Client, ct);
        }
        catch (OperationCanceledException) { return; }
        catch { }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
        ScheduleNext(nextDelay);
    }

    public static async Task<long> RunCycleAsync(LiftApiClient client, CancellationToken ct)
    {
        long now = HomeDb.Now();
        var status = LoadJson(StatusKey);
        int found = 0, errors = 0;
        long nextDelay = DefaultIntervalWithJitterMs();

        if (client == null) return nextDelay;

        int curYear = DateTime.UtcNow.Year;
        var queries = new List<string> { curYear.ToString(CultureInfo.InvariantCulture) };
        if (DateTime.UtcNow.Month <= 4) queries.Add((curYear - 1).ToString(CultureInfo.InvariantCulture));

        var rawCandidates = new Dictionary<long, JObject>();
        foreach (var q in queries)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var res = await client.Search(q, ct);
                if (res?["items"] is JArray items)
                {
                    foreach (var it in items.OfType<JObject>())
                    {
                        long id = (long?)it["id"] ?? 0;
                        if (id > 0 && !rawCandidates.ContainsKey(id)) rawCandidates[id] = it;
                    }
                }
            }
            catch (InvalidDataException ex) when (ex.Message is "lift_api_credentials_rejected" or "lift_rate_limited")
            {
                int prevHours = (int?)status["backoff_hours"] ?? 0;
                int nextHours = prevHours <= 0 ? 6 : prevHours == 6 ? 24 : 72;
                long backoffMs = nextHours * 3600_000L;
                SaveJson(StatusKey, new JObject
                {
                    ["at"] = now,
                    ["found"] = 0,
                    ["errors"] = 1,
                    ["last_error"] = ex.Message,
                    ["backoff_hours"] = nextHours,
                    ["backoff_until"] = now + backoffMs,
                    ["next_at"] = now + backoffMs
                });
                return backoffMs;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { errors++; }
        }

        var matched = LiftBindings.GetMatchedItemIds();
        var tmdbExists = PruneTmdbExists(LoadJson(TmdbExistsKey), now);
        var storeMap = new Dictionary<long, JObject>();
        foreach (var lc in LiftOnlyStore.List())
        {
            long lid = (long?)lc["lift_id"] ?? 0;
            if (lid > 0) storeMap[lid] = lc;
        }

        var freshToAdd = new List<JObject>();
        int tmdbChecks = 0;

        foreach (var cand in rawCandidates.Values)
        {
            if (tmdbChecks >= 12) break;
            ct.ThrowIfCancellationRequested();

            long id = (long?)cand["id"] ?? 0;
            if (id <= 0 || matched.Contains(id) || storeMap.ContainsKey(id)) continue;
            if (tmdbExists[id.ToString(CultureInfo.InvariantCulture)] != null) continue;

            int yr = (int?)cand["year"] ?? 0;
            if (yr < curYear - 1 || yr > curYear + 1) continue;

            int type = (int?)cand["type"] ?? 0;
            string media = type is 3 or 7 ? "tv" : type is 1 or 2 or 6 ? "movie" : null;
            if (media == null) continue;

            string name = ((string)cand["name"] ?? "").Trim();
            if (name.Length < 2) continue;

            var tmpCard = LiftMatcher.LiftOnlyCard(cand, media);
            if (tmpCard == null || !Availability.HasRu(tmpCard)) continue;

            tmdbChecks++;
            if (tmdbChecks > 1) await Task.Delay(400, ct);

            var check = await CheckCandidateInTmdbAsync(cand, media, ct);
            if (check.error)
            {
                errors++;
                continue; // fail-closed
            }
            if (check.exists)
            {
                tmdbExists[id.ToString(CultureInfo.InvariantCulture)] = now + SevenDaysMs;
                continue;
            }

            freshToAdd.Add(tmpCard);
            found++;
        }

        if (freshToAdd.Count > 0) LiftOnlyStore.PutRange(freshToAdd);

        long lastReval = (long?)status["reval_at"] ?? 0;
        if (now - lastReval >= DayMs)
        {
            int revalChecks = 0;
            foreach (var existing in storeMap.Values)
            {
                if (revalChecks >= 5 || tmdbChecks >= 16) break;
                ct.ThrowIfCancellationRequested();
                long lid = (long?)existing["lift_id"] ?? 0;
                string media = (string)existing["media_type"] ?? "movie";
                if (lid <= 0 || (media != "movie" && media != "tv")) continue;

                string name = ((string)(media == "tv" ? existing["name"] : existing["title"]) ?? "").Trim();
                string orig = ((string)(media == "tv" ? existing["original_name"] : existing["original_title"]) ?? "").Trim();
                string d = (string)(media == "tv" ? existing["first_air_date"] : existing["release_date"]) ?? "";
                int lyr = d.Length >= 4 && int.TryParse(d[..4], out int py) ? py : 0;
                int type = media == "tv" ? 3 : 1;
                var mock = new JObject { ["id"] = lid, ["name"] = name, ["origin_name"] = orig, ["year"] = lyr, ["type"] = type };

                revalChecks++;
                tmdbChecks++;
                await Task.Delay(400, ct);

                var check = await CheckCandidateInTmdbAsync(mock, media, ct);
                if (!check.error && check.exists)
                {
                    LiftOnlyStore.Remove(lid);
                    tmdbExists[lid.ToString(CultureInfo.InvariantCulture)] = now + ThirtyDaysMs;
                    if (check.bestScore >= 75 && check.bestTmdb > 0)
                    {
                        try { await LiftMatcher.EnsureMatchedAsync(client, media, check.bestTmdb, ct); } catch { }
                    }
                }
            }
            status["reval_at"] = now;
        }

        SaveJson(TmdbExistsKey, tmdbExists);
        SaveJson(StatusKey, new JObject
        {
            ["at"] = now,
            ["reval_at"] = (long?)status["reval_at"] ?? now,
            ["found"] = found,
            ["errors"] = errors,
            ["backoff_hours"] = 0,
            ["backoff_until"] = 0,
            ["next_at"] = now + nextDelay
        });
        return nextDelay;
    }

    public static async Task<(bool exists, bool error, long bestTmdb, int bestScore)> CheckCandidateInTmdbAsync(
        JObject cand, string media, CancellationToken ct, Func<string, Task<JObject>> tmdbSearch = null)
    {
        if (tmdbSearch == null) tmdbSearch = q => KpMap.TmdbRaw($"search/{media}?query={Uri.EscapeDataString(q)}&language=ru-RU&include_adult=false&page=1");
        string name = ((string)cand["name"] ?? "").Trim();
        string orig = ((string)cand["origin_name"] ?? "").Trim();
        int lyr = (int?)cand["year"] ?? 0;

        var queries = new List<string>();
        if (!string.IsNullOrEmpty(name)) queries.Add(name);
        if (!string.IsNullOrEmpty(orig) && !string.Equals(orig, name, StringComparison.OrdinalIgnoreCase)) queries.Add(orig);
        if (queries.Count == 0) return (false, false, 0, 0);

        bool anyValid = false;
        long bestTmdb = 0;
        int bestScore = 0;

        foreach (var q in queries)
        {
            JObject data;
            try { data = await tmdbSearch(q); }
            catch { return (false, true, 0, 0); }

            if (data == null || data["results"] is not JArray arr || (bool?)data["success"] == false)
                return (false, true, 0, 0);

            anyValid = true;
            foreach (var item in arr.OfType<JObject>())
            {
                string ru = ((string)(media == "tv" ? item["name"] : item["title"]) ?? "").Trim();
                string tOrig = ((string)(media == "tv" ? item["original_name"] : item["original_title"]) ?? "").Trim();
                string d = (string)(media == "tv" ? item["first_air_date"] : item["release_date"]) ?? "";
                int tYear = d.Length >= 4 && int.TryParse(d[..4], out int py) ? py : 0;
                if (lyr > 0 && (tYear <= 0 || Math.Abs(tYear - lyr) > 1)) continue;

                var titles = new List<string>();
                if (!string.IsNullOrEmpty(ru)) titles.Add(ru);
                if (!string.IsNullOrEmpty(tOrig)) titles.Add(tOrig);
                if (titles.Count == 0) continue;

                int score = LiftMatcher.ScoreCandidate(titles, tYear, media, cand);
                if (score >= 60 && score > bestScore)
                {
                    bestScore = score;
                    bestTmdb = (long?)item["id"] ?? 0;
                }
            }
            if (bestScore >= 60) return (true, false, bestTmdb, bestScore);
        }

        return anyValid ? (false, false, 0, 0) : (false, true, 0, 0);
    }

    static JObject PruneTmdbExists(JObject db, long now)
    {
        var clean = new JObject();
        foreach (var p in db.Properties())
            if (p.Value.Type == JTokenType.Integer && (long)p.Value > now)
                clean[p.Name] = p.Value;
        return clean;
    }

    static JObject LoadJson(string key)
    {
        try
        {
            string raw = HomeDb.Get(key);
            if (!string.IsNullOrEmpty(raw)) return JObject.Parse(raw);
        }
        catch { }
        return new JObject();
    }

    static void SaveJson(string key, JObject obj)
    {
        try { HomeDb.Set(key, obj.ToString(Formatting.None)); } catch { }
    }
}
