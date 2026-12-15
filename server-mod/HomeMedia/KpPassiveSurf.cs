using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

public static class KpPassiveSurf
{
    static readonly object surfLock = new();
    static readonly Random rng = new();
    static CancellationTokenSource schedulerCts;
    static CancellationTokenSource activeCts;
    static long lastLiveTicks;
    static long softPauseUntilTicks;

    static bool running;
    static string activeMode;
    static string activeScope;
    static bool activeSecondaryOnly;
    static string lastUsedSlot;
    static DateTime? startedAtUtc;
    static int processedCount;
    static int foundCount;
    static int skippedCount;
    static int hasRuFilteredCount;
    static readonly Dictionary<string, int> byCategory = new();
    static string stopReason;
    static DateTime? nextScheduledUtc;

    const string KillUntilKey = "kp_surf_kill_until";
    const string KillReasonKey = "kp_surf_kill_reason";
    const string DayRunsKey = "kp_surf_day_runs";
    const string SurfSeenPrefix = "kp_surf_seen:";
    const long SurfSeenTtlSec = 86400;

    public static void Start()
    {
        lock (surfLock)
        {
            if (schedulerCts != null) return;
            schedulerCts = new CancellationTokenSource();
            var ct = schedulerCts.Token;
            _ = Task.Run(() => SchedulerLoop(ct), ct);
        }
    }

    public static void Stop()
    {
        CancellationTokenSource sched;
        lock (surfLock)
        {
            sched = schedulerCts;
            schedulerCts = null;
        }
        try { sched?.Cancel(); } catch (ObjectDisposedException) { }
        try { sched?.Dispose(); } catch { }
        CancelCurrentSurf("shutdown");
    }

    public static void NoteLiveActivity(string activeSlot = null)
    {
        Volatile.Write(ref lastLiveTicks, Environment.TickCount64);
        bool pauseOnly = false;
        lock (surfLock)
        {
            if (running && activeMode == "manual" && activeSecondaryOnly
                && !string.IsNullOrEmpty(activeSlot)
                && KpBrowser.IsPrimarySlot(activeSlot)
                && !string.Equals(activeSlot, lastUsedSlot, StringComparison.OrdinalIgnoreCase))
            {
                pauseOnly = true;
            }
        }
        if (pauseOnly)
        {
            Volatile.Write(ref softPauseUntilTicks, Environment.TickCount64 + 45_000L);
            return;
        }
        CancelCurrentSurf("live_activity");
    }

    static bool CancelCurrentSurf(string reason)
    {
        CancellationTokenSource cts;
        lock (surfLock)
        {
            cts = activeCts;
            if (cts == null) return false;
            if (string.IsNullOrEmpty(stopReason)) stopReason = reason;
        }
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    public static bool IsKillSwitched => ReadKillSwitch().until != null;
    public static void TriggerKillSwitch(string reason) => SetKillSwitch(reason);

    static (DateTime? until, string reason) ReadKillSwitch()
    {
        string rawUntil = HomeDb.Get(KillUntilKey);
        string reason = HomeDb.Get(KillReasonKey);
        if (long.TryParse(rawUntil, out long ms) && ms > HomeDb.Now())
            return (DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, reason);
        return (null, null);
    }

    static void SetKillSwitch(string reason)
    {
        long untilMs = HomeDb.Now() + 24L * 3600_000;
        HomeDb.Set(KillUntilKey, untilMs.ToString(CultureInfo.InvariantCulture));
        HomeDb.Set(KillReasonKey, reason ?? "rate_limit");
    }

    static (string date, int count) ReadDayRuns(DateTime localNow)
    {
        string today = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string raw = HomeDb.Get(DayRunsKey) ?? "";
        var parts = raw.Split(':');
        if (parts.Length == 2 && parts[0] == today && int.TryParse(parts[1], out int n))
            return (today, Math.Max(0, n));
        return (today, 0);
    }

    static void IncrementDayRuns(DateTime localNow)
    {
        var (today, count) = ReadDayRuns(localNow);
        HomeDb.Set(DayRunsKey, $"{today}:{count + 1}");
    }

    static bool SlotsBusy(KpBrowser.CatalogSlotPolicy policy = KpBrowser.CatalogSlotPolicy.PreferSecondary)
        => !KpBrowser.HasFreeCatalogSlot(policy);

    static bool WasRecentlyScanned(string vKey)
    {
        string raw = HomeDb.Get(SurfSeenPrefix + vKey);
        if (long.TryParse(raw, out long prevSec))
            return DateTimeOffset.UtcNow.ToUnixTimeSeconds() - prevSec < SurfSeenTtlSec;
        return false;
    }

    static void MarkRecentlyScanned(string vKey)
        => HomeDb.Set(SurfSeenPrefix + vKey, DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

    static int NextJitterMs() { lock (rng) return rng.Next(1500, 3501); }

    static bool InActiveWindow(DateTime localNow) => localNow.Hour >= 9 || localNow.Hour < 1;

    public static JObject Status()
    {
        var (killUntil, killReason) = ReadKillSwitch();
        lock (surfLock)
        {
            var cats = new JObject();
            foreach (var kv in byCategory) cats[kv.Key] = kv.Value;
            return new JObject
            {
                ["running"] = running,
                ["mode"] = activeMode,
                ["scope"] = activeScope,
                ["secondary_only"] = activeSecondaryOnly,
                ["last_slot"] = lastUsedSlot,
                ["started_at"] = startedAtUtc?.ToString("o", CultureInfo.InvariantCulture),
                ["processed"] = processedCount,
                ["found"] = foundCount,
                ["skipped"] = skippedCount,
                ["has_ru_filtered"] = hasRuFilteredCount,
                ["by_category"] = cats,
                ["stop_reason"] = stopReason,
                ["kill_until"] = killUntil?.ToString("o", CultureInfo.InvariantCulture),
                ["kill_reason"] = killReason,
                ["next_scheduled_at"] = nextScheduledUtc?.ToString("o", CultureInfo.InvariantCulture),
                ["catalog_enabled"] = KpBrowser.CaptureEnabled && KpBrowser.CaptureMappedCatalog
            };
        }
    }

    public static (int code, JObject body) StartManual(string scope = null, int? maxCards = null, int? maxMinutes = null, bool? secondaryOnly = null)
    {
        if (!KpBrowser.CaptureEnabled || !KpBrowser.CaptureMappedCatalog)
            return (503, new JObject { ["error"] = "no_catalog" });
        string normScope = string.IsNullOrWhiteSpace(scope) ? "all" : scope.Trim().ToLowerInvariant();
        if (normScope != "all" && normScope != "novelties")
            return (400, new JObject { ["error"] = "bad_scope" });
        bool secOnly = secondaryOnly ?? (normScope == "novelties");
        int cards = Math.Clamp(maxCards ?? (normScope == "novelties" ? 24 : 25), 1, 36);
        int mins = Math.Clamp(maxMinutes ?? (normScope == "novelties" ? 25 : 15), 1, 30);

        var (killUntil, killReason) = ReadKillSwitch();
        if (killUntil != null)
            return (409, new JObject
            {
                ["error"] = "kill_switch_active",
                ["reason"] = killReason ?? "rate_limit",
                ["until"] = killUntil.Value.ToString("o", CultureInfo.InvariantCulture)
            });
        var policy = secOnly ? KpBrowser.CatalogSlotPolicy.SecondaryOnly : KpBrowser.CatalogSlotPolicy.PreferSecondary;
        if (!KpBrowser.HasFreeCatalogSlot(policy))
            return (409, new JObject { ["error"] = secOnly ? "no_secondary_slot" : "playback_active" });

        return LaunchSession("manual", cards, mins, normScope, secOnly);
    }

    public static (int code, JObject body) StopManual()
    {
        bool had = CancelCurrentSurf("manual_stop");
        return (200, new JObject { ["ok"] = true, ["running"] = had });
    }

    static (int code, JObject body) LaunchSession(string mode, int maxCards, int maxMinutes, string scope, bool secondaryOnly)
    {
        CancellationTokenSource cts;
        CancellationTokenSource sched;
        lock (surfLock)
        {
            if (running || activeCts != null)
                return (409, new JObject { ["error"] = "surf_already_running" });
            sched = schedulerCts;
            cts = sched != null
                ? CancellationTokenSource.CreateLinkedTokenSource(sched.Token)
                : new CancellationTokenSource();
            activeCts = cts;
            running = true;
            activeMode = mode;
            activeScope = scope;
            activeSecondaryOnly = secondaryOnly;
            lastUsedSlot = null;
            startedAtUtc = DateTime.UtcNow;
            processedCount = 0;
            foundCount = 0;
            skippedCount = 0;
            hasRuFilteredCount = 0;
            byCategory.Clear();
            stopReason = null;
            Volatile.Write(ref softPauseUntilTicks, 0);
        }
        _ = Task.Run(() => RunSessionAsync(cts, mode, maxCards, maxMinutes, scope, secondaryOnly));
        return (200, new JObject { ["ok"] = true, ["running"] = true, ["mode"] = mode, ["scope"] = scope, ["secondary_only"] = secondaryOnly, ["max_cards"] = maxCards, ["max_minutes"] = maxMinutes });
    }

    static async Task SchedulerLoop(CancellationToken ct)
    {
        var plannedSlotsUtc = new List<DateTime>();
        string plannedDate = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(60), ct);
                if (!KpBrowser.CaptureEnabled || !KpBrowser.CaptureMappedCatalog) continue;

                var localNow = DateTime.Now;
                string today = localNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                if (plannedDate != today)
                {
                    plannedDate = today;
                    plannedSlotsUtc.Clear();
                    var baseLocal = localNow.Date;
                    // 4 случайные короткие микро-сессии в окне 09:30–23:45 с интервалом >= 3 ч (~36 карточек/день)
                    int[][] windows = { new[] { 570, 720 }, new[] { 780, 960 }, new[] { 1020, 1200 }, new[] { 1260, 1425 } };
                    lock (rng)
                    {
                        int prevMin = -200;
                        foreach (var w in windows)
                        {
                            int lo = Math.Max(w[0], prevMin + 180);
                            if (lo >= w[1]) continue;
                            int m = rng.Next(lo, w[1] + 1);
                            prevMin = m;
                            plannedSlotsUtc.Add(TimeZoneInfo.ConvertTimeToUtc(baseLocal.AddMinutes(m)));
                        }
                    }
                }

                var (_, doneToday) = ReadDayRuns(localNow);
                DateTime? nextUtc = doneToday < plannedSlotsUtc.Count ? plannedSlotsUtc[doneToday] : null;
                lock (surfLock) nextScheduledUtc = nextUtc;

                if (nextUtc == null || DateTime.UtcNow < nextUtc.Value) continue;
                if (!InActiveWindow(localNow)) continue;

                var (killUntil, _) = ReadKillSwitch();
                if (killUntil != null) continue;
                if (SlotsBusy(KpBrowser.CatalogSlotPolicy.PreferSecondary)) continue;

                long liveElapsed = Environment.TickCount64 - Volatile.Read(ref lastLiveTicks);
                if (Volatile.Read(ref lastLiveTicks) != 0 && liveElapsed < 15L * 60_000) continue;

                lock (surfLock)
                {
                    if (running || activeCts != null) continue;
                }
                IncrementDayRuns(localNow);
                LaunchSession("scheduled", maxCards: 9, maxMinutes: 12, scope: "all", secondaryOnly: false);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    static int NextDelaySeconds(int processed)
    {
        lock (rng)
        {
            if (processed > 0 && processed % 5 == 0)
                return rng.Next(42, 51);
            return rng.Next(22, 41);
        }
    }

    sealed class NoveltyStream
    {
        public readonly string Category;
        public readonly string Media;
        public readonly bool FilterRu;
        public readonly bool FilterNonAnime;
        public int Page;
        public bool Exhausted;
        public readonly Queue<JObject> Buffer = new();

        public NoveltyStream(string category, string media, bool filterRu = false, bool filterNonAnime = false)
        {
            Category = category;
            Media = media;
            FilterRu = filterRu;
            FilterNonAnime = filterNonAnime;
        }
    }

    static async Task WaitSoftPauseAsync(DateTime deadline, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            long until = Volatile.Read(ref softPauseUntilTicks);
            long rem = until - Environment.TickCount64;
            if (rem <= 0) return;
            if (DateTime.UtcNow.AddMilliseconds(rem) >= deadline) throw new OperationCanceledException();
            await Task.Delay((int)Math.Min(rem, 5000), ct);
        }
    }

    static async Task<(int code, string status)> ScanCardAsync(
        string media, long tmdb, long kp, int targetSeason, string title, int year, JObject card, bool recordAttempt, CancellationToken ct)
    {
        bool serial = media == "tv";
        int code = 0;
        JObject body = null;
        if (kp > 0)
        {
            (code, body) = await ReadCaptureCatalogPollAsync(kp, serial, title, targetSeason, ct, recordAttempt);
            if (code == 200 && body?["item"] is JObject capItem)
            {
                KpItemStore.RememberCaptureItem(capItem);
                AltsController.InvalidateKp();
                lock (surfLock) foundCount++;
            }
            return (code, code == 200 ? "ok" : null);
        }

        if (string.IsNullOrEmpty(title) || year is < 1870 or > 2100)
            return (0, "skip");

        var searchDeadline = DateTime.UtcNow.AddSeconds(45);
        bool poll = false;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < searchDeadline)
        {
            (code, body) = await KpBrowser.SearchCaptureCatalog(tmdb, serial, title, year, poll, ct);
            if (code != 202) break;
            poll = true;
            await Task.Delay(TimeSpan.FromSeconds(3.5), ct);
        }
        string st = (string)body?["status"];
        if (code == 200 && body != null)
        {
            if (body["match"]?.Type == JTokenType.Integer)
            {
                long matched = KpMap.RememberCaptureMatch(tmdb, media, (long)body["match"], card);
                if (matched > 0)
                {
                    await Task.Delay(NextJitterMs(), ct);
                    var (cCode, cBody) = await ReadCaptureCatalogPollAsync(matched, serial, title, targetSeason, ct, recordAttempt);
                    if (cCode == 200 && cBody?["item"] is JObject capItem)
                    {
                        KpItemStore.RememberCaptureItem(capItem);
                        AltsController.InvalidateKp();
                        lock (surfLock) foundCount++;
                    }
                    return (cCode, cCode == 200 ? "ok" : null);
                }
            }
            else if (st == "not_found")
            {
                KpMap.RememberCaptureMissing(tmdb, media);
            }
        }
        return (code, st);
    }

    static async Task<bool> FillNoveltyBufferAsync(NoveltyStream s, CancellationToken ct)
    {
        if (s.Exhausted) return false;
        while (!s.Exhausted && s.Buffer.Count == 0 && !ct.IsCancellationRequested)
        {
            int page = ++s.Page;
            if (page > 10) { s.Exhausted = true; return false; }
            JArray items;
            int totalPages;
            try
            {
                (items, totalPages) = s.Category switch
                {
                    "movie" => await KpUnified.NewReleases("movie", page, null, requireSource: true),
                    "tv" => await KpUnified.NewReleases("tv", page, null, "no", requireSource: true),
                    "anime_tv" => await KpUnified.AnimeList(page),
                    "anime_movie" => await KpUnified.AnimeMovieList(page),
                    "cartoon_movie" => await KpUnified.CartoonList(page),
                    "cartoon_tv" => await KpUnified.CartoonSeriesList(page),
                    _ => (null, 1)
                };
            }
            catch
            {
                s.Exhausted = true;
                return false;
            }
            if (items == null || items.Count == 0) { s.Exhausted = true; return false; }
            if (page >= totalPages) s.Exhausted = true;

            foreach (var c in items.Children<JObject>())
            {
                if (s.FilterNonAnime && CardKind.IsAnime(c)) continue;
                if (s.FilterRu && !Availability.HasRu(c))
                {
                    lock (surfLock) hasRuFilteredCount++;
                    continue;
                }
                s.Buffer.Enqueue(c);
            }
        }
        return s.Buffer.Count > 0;
    }

    static async Task RunSessionAsync(CancellationTokenSource cts, string mode, int maxCards, int maxMinutes, string scope, bool secondaryOnly)
    {
        var ct = cts.Token;
        var policy = secondaryOnly ? KpBrowser.CatalogSlotPolicy.SecondaryOnly : KpBrowser.CatalogSlotPolicy.PreferSecondary;
        KpBrowser.SlotPolicy.Value = policy;
        using var _obs = KpBrowser.EnterSlotObserver(slot => { lock (surfLock) lastUsedSlot = slot; });
        var deadline = DateTime.UtcNow.AddMinutes(maxMinutes);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        int consecutiveErrors = 0;
        string finalReason = "completed";

        try
        {
            if (scope == "all")
            {
                int myBudget = Math.Max(1, (maxCards * 6) / 10);
                var myQueue = await BuildMySurfQueueAsync(ct);
                foreach (var job in myQueue)
                {
                    ct.ThrowIfCancellationRequested();
                    await WaitSoftPauseAsync(deadline, ct);
                    if (DateTime.UtcNow >= deadline) { finalReason = "time_budget"; break; }
                    lock (surfLock) { if (processedCount >= myBudget || processedCount >= maxCards) break; }
                    if (SlotsBusy(policy)) { finalReason = "slot_busy"; break; }
                    string vKey = $"tv:{job.tmdb}";
                    if (!visited.Add(vKey)) continue;

                    int code = 0;
                    string status = null;
                    try
                    {
                        (code, status) = await ScanCardAsync("tv", job.tmdb, job.kp, job.targetSeason, job.kp > 0 ? null : job.title, job.year, job.card, recordAttempt: true, ct);
                        if (status == "skip") continue;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { code = 502; }

                    if (code is 200 or 404 || status is "not_found" or "ambiguous")
                        MarkRecentlyScanned(vKey);

                    lock (surfLock)
                    {
                        processedCount++;
                        byCategory["my"] = byCategory.GetValueOrDefault("my") + 1;
                    }
                    if (code is 429 or 403 or 401) { SetKillSwitch($"http_{code}"); finalReason = $"kill_switch_{code}"; break; }
                    if (code is 409 or 503) { finalReason = "slot_busy"; break; }
                    if (code is >= 500 or 0) { if (++consecutiveErrors >= 3) { finalReason = "errors"; break; } }
                    else consecutiveErrors = 0;

                    int delaySec;
                    int doneCount;
                    lock (surfLock) { doneCount = processedCount; delaySec = NextDelaySeconds(processedCount); }
                    if (doneCount >= maxCards || DateTime.UtcNow.AddSeconds(delaySec) >= deadline) break;
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
                }
            }

            // Round-robin по 6 категориям новинок в случайном порядке на каждый запуск
            var streams = new[]
            {
                new NoveltyStream("movie", "movie", filterNonAnime: true),
                new NoveltyStream("tv", "tv"),
                new NoveltyStream("anime_tv", "tv", filterRu: true),
                new NoveltyStream("anime_movie", "movie", filterRu: true),
                new NoveltyStream("cartoon_movie", "movie"),
                new NoveltyStream("cartoon_tv", "tv")
            };
            lock (rng)
            {
                for (int i = streams.Length - 1; i > 0; i--)
                {
                    int j = rng.Next(i + 1);
                    (streams[i], streams[j]) = (streams[j], streams[i]);
                }
            }
            int rrIdx = 0;
            int emptyPasses = 0;

            while (finalReason == "completed" && !ct.IsCancellationRequested && DateTime.UtcNow < deadline && emptyPasses < streams.Length)
            {
                lock (surfLock)
                {
                    if (processedCount >= maxCards) { finalReason = "budget_reached"; break; }
                }
                if (mode == "scheduled" && !InActiveWindow(DateTime.Now))
                {
                    finalReason = "outside_window";
                    break;
                }
                await WaitSoftPauseAsync(deadline, ct);
                if (SlotsBusy(policy)) { finalReason = "slot_busy"; break; }

                var s = streams[rrIdx];
                rrIdx = (rrIdx + 1) % streams.Length;

                JObject card = null;
                long tmdb = 0, kp = 0;
                string vKey = null, title = null;
                int year = 0;
                while (await FillNoveltyBufferAsync(s, ct))
                {
                    var cand = s.Buffer.Dequeue();
                    long tid = (long?)cand["id"] ?? 0;
                    if (tid <= 0 || tid > int.MaxValue) continue;
                    string vk = $"{s.Media}:{tid}";
                    if (!visited.Add(vk)) continue;
                    long k = KpMap.CachedKp(s.Media, tid);
                    if ((k <= 0 && KpMap.IsKnown(s.Media, tid)) || WasRecentlyScanned(vk))
                    {
                        lock (surfLock) skippedCount++;
                        continue;
                    }
                    if (k > 0)
                    {
                        var existing = KpItemStore.Get(k);
                        if (existing != null && ((string)existing["voices_state"] == "ready" || ((int?)existing["max_height"] ?? 0) > 0))
                        {
                            lock (surfLock) skippedCount++;
                            continue;
                        }
                    }
                    bool ser = s.Media == "tv";
                    string ttl = ((string)cand[ser ? "name" : "title"])?.Trim();
                    string dt = (string)cand[ser ? "first_air_date" : "release_date"];
                    if (string.IsNullOrEmpty(ttl) || ttl.Length > 160 || string.IsNullOrEmpty(dt) || dt.Length < 4
                        || !int.TryParse(dt.AsSpan(0, 4), out int yr) || yr is < 1870 or > 2100)
                        continue;
                    card = cand; tmdb = tid; kp = k; vKey = vk; title = ttl; year = yr;
                    break;
                }

                if (card == null)
                {
                    emptyPasses++;
                    continue;
                }
                emptyPasses = 0;

                int code = 0;
                string status = null;
                try
                {
                    (code, status) = await ScanCardAsync(s.Media, tmdb, kp, 0, title, year, card, recordAttempt: false, ct);
                }
                catch (OperationCanceledException) { throw; }
                catch { code = 502; }

                if (code is 200 or 404 || status is "not_found" or "ambiguous")
                    MarkRecentlyScanned(vKey);

                lock (surfLock)
                {
                    processedCount++;
                    byCategory[s.Category] = byCategory.GetValueOrDefault(s.Category) + 1;
                }

                if (code is 429 or 403 or 401)
                {
                    SetKillSwitch($"http_{code}");
                    finalReason = $"kill_switch_{code}";
                    break;
                }
                if (code is 409 or 503)
                {
                    finalReason = "slot_busy";
                    break;
                }
                if (code is >= 500 or 0)
                {
                    if (++consecutiveErrors >= 3) { finalReason = "errors"; break; }
                }
                else
                {
                    consecutiveErrors = 0;
                }

                int curProcessed;
                lock (surfLock) curProcessed = processedCount;
                if (curProcessed >= maxCards)
                {
                    finalReason = "budget_reached";
                    break;
                }
                int delay = NextDelaySeconds(curProcessed);
                if (DateTime.UtcNow.AddSeconds(delay) >= deadline)
                {
                    finalReason = "time_budget";
                    break;
                }
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        catch (OperationCanceledException)
        {
            lock (surfLock) finalReason = stopReason ?? "cancelled";
        }
        catch
        {
            finalReason = "errors";
        }
        finally
        {
            KpBrowser.SlotPolicy.Value = KpBrowser.CatalogSlotPolicy.Default;
            lock (surfLock)
            {
                if (string.IsNullOrEmpty(stopReason) || stopReason == "completed")
                    stopReason = finalReason;
                running = false;
                activeMode = null;
                if (ReferenceEquals(activeCts, cts))
                    activeCts = null;
            }
            try { cts.Dispose(); } catch { }
        }
    }

    static async Task<(int code, JObject body)> ReadCaptureCatalogPollAsync(long kp, bool serial, string title, int season, CancellationToken ct, bool recordAttempt)
    {
        var readDeadline = DateTime.UtcNow.AddSeconds(45);
        bool recorded = false;
        int code = 0;
        JObject body = null;
        while (!ct.IsCancellationRequested && DateTime.UtcNow < readDeadline)
        {
            (code, body) = await KpBrowser.ReadCaptureCatalog(kp, serial, title, season, ct);
            if (recordAttempt && !recorded && code is 200 or 202 or 404)
            {
                KinoPubController.RecordAutoScanAttempt(kp, season);
                recorded = true;
            }
            if (code != 202) break;
            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }
        return (code, body);
    }

    sealed class MySurfJob
    {
        public long tmdb;
        public long kp;
        public int targetSeason;
        public string title;
        public int year;
        public JObject card;
        public DateTime airUtc;
    }

    static async Task<List<MySurfJob>> BuildMySurfQueueAsync(CancellationToken ct)
    {
        var ids = ProfileLibrary.AllMyTvIds();
        if (ids.Count == 0) return new List<MySurfJob>();
        var list = new List<MySurfJob>();
        using var sem = new SemaphoreSlim(3, 3);
        var tasks = ids.Where(id => id > 0 && id <= int.MaxValue).Select(async tmdb =>
        {
            await sem.WaitAsync(ct);
            try
            {
                long kp = KpMap.CachedKp("tv", tmdb);
                if (kp <= 0 && KpMap.IsKnown("tv", tmdb)) return null;
                var card = await KpMap.TmdbCard("tv", tmdb);
                if (card == null) return null;
                var aired = KpUnified.AiredFromCard(card) ?? await KpUnified.AiredCounts(tmdb);
                int targetSeason = 0;
                if (kp > 0)
                {
                    var stored = KpItemStore.Get(kp);
                    if (stored == null)
                        targetSeason = aired != null && aired.Count > 0 ? aired.Keys.Where(k => k > 0).DefaultIfEmpty(0).Max() : 0;
                    else
                    {
                        targetSeason = KpItemStore.FirstBehindSeason(stored, aired);
                        if (targetSeason <= 0) return null;
                    }
                }
                string airStr = (string)(card["last_episode_to_air"]?["air_date"] ?? card["first_air_date"]) ?? "";
                DateTime.TryParse(airStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTime airUtc);
                if (kp > 0)
                {
                    double ageHours = airUtc == default ? 999 : (DateTime.UtcNow - airUtc).TotalHours;
                    long backoffSec = ageHours < 48 ? 9000 : (ageHours <= 168 ? 21600 : 86400);
                    if (!KinoPubController.CanStartAutoScan(kp, targetSeason, backoffSec)) return null;
                }
                string title = ((string)card["name"])?.Trim();
                string date = (string)card["first_air_date"];
                int.TryParse(date is { Length: >= 4 } ? date.Substring(0, 4) : "", out int year);
                return new MySurfJob { tmdb = tmdb, kp = kp, targetSeason = targetSeason, title = title, year = year, card = card, airUtc = airUtc };
            }
            catch { return null; }
            finally { sem.Release(); }
        }).ToList();

        var results = await Task.WhenAll(tasks);
        foreach (var r in results) if (r != null) list.Add(r);
        return list.OrderByDescending(x => x.airUtc).ToList();
    }
}
