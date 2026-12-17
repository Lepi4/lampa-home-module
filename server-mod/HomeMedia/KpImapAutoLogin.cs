using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

static class KpImapAutoLogin
{
    const string ConfigKey = "kp_imap_config";
    const string BreakerKey = "kp_imap_breaker";
    const string SharedCredsKey = "kp_shared_credentials";

    internal const int DefaultPort = 993;
    internal const long InterSlotPauseMs = 25_000;
    internal const long PerSlotCooldownMs = 120_000;
    internal const long SessionThrashWindowMs = 30 * 60_000L;
    internal const int MaxHourlySuccesses = 3;
    internal const int MaxDailySuccesses = 8;
    internal const int TaskTimeoutMs = 170_000;
    internal const int PollTimeoutMs = 90_000;
    internal const int PollIntervalMs = 4_500;
    internal const int ChallengeMarginMs = 150_000;

    static readonly object StateLock = new();
    static readonly SemaphoreSlim GlobalGate = new(1, 1);
    static readonly Channel<QueuedJob> Queue = Channel.CreateUnbounded<QueuedJob>();
    static readonly HashSet<string> QueuedSlots = new(StringComparer.Ordinal);
    static readonly ConcurrentDictionary<string, long> SlotCooldownUntil = new(StringComparer.Ordinal);

    static bool bootChecked;
    static bool consumerStarted;
    static long lastAttemptEndedAt;
    static string runningSlot;
    static CancellationTokenSource activeCts;
    static BreakerState breakerCache;

    internal static Func<string, int, string, string, CancellationToken, Task<KpImapClient.Session>> ConnectImapAsync
        = (host, port, mail, pass, ct) => KpImapClient.Session.ConnectAndLoginAsync(host, port, mail, pass, ct);

    internal static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> SendWorkerSessionAsync
        = (req, ct) => KpBrowser.SendCaptureSession(req, ct);

    internal static Func<string, (KpChromeBindings.Binding Binding, string Worker, string BusyError)> TryAcquireSlotForImap
        = KinoPubController.TryBeginImapSlot;

    internal static Action<string> ReleaseSlotForImap = KinoPubController.EndImapSlot;
    internal static Func<string, long, bool> IsSlotRevisionCurrent = KinoPubController.IsImapSlotRevisionCurrent;
    internal static Func<KpChromeBindings.Binding, bool> HasSlotCredentials = KinoPubController.HasChromeCredentials;
    internal static Func<string> GetSecret = () => KpBrowser.CaptureSessionKey;

    sealed record QueuedJob(string Slot, int BusyRetries);

    internal sealed class ImapConfig
    {
        [JsonProperty("enabled")] public bool Enabled { get; set; }
        [JsonProperty("host")] public string Host { get; set; } = "imap.yandex.ru";
        [JsonProperty("port")] public int Port { get; set; } = DefaultPort;
        [JsonProperty("mail")] public string Mail { get; set; } = "";
        [JsonProperty("sealed_app")] public string SealedApp { get; set; } = "";
        [JsonProperty("sender_domains")] public string[] SenderDomains { get; set; }
    }

    internal sealed class BreakerState
    {
        [JsonProperty("tripped")] public bool Tripped { get; set; }
        [JsonProperty("reason")] public string Reason { get; set; }
        [JsonProperty("slot")] public string Slot { get; set; }
        [JsonProperty("tripped_at")] public long TrippedAt { get; set; }
        [JsonProperty("until")] public long Until { get; set; }
        [JsonProperty("transient_streak")] public int TransientStreak { get; set; }
        [JsonProperty("in_flight_slot")] public string InFlightSlot { get; set; }
        [JsonProperty("in_flight_at")] public long InFlightAt { get; set; }
        [JsonProperty("success_at")] public List<long> SuccessAt { get; set; } = new();
        [JsonProperty("slot_success_at")] public Dictionary<string, long> SlotSuccessAt { get; set; } = new();
        [JsonProperty("last_result")] public JObject LastResult { get; set; }
    }

    internal sealed class SharedCredentials
    {
        [JsonProperty("login")] public string Login { get; set; } = "";
        [JsonProperty("sealed_password")] public string SealedPassword { get; set; } = "";
    }

    static AesGcm Cipher(string secret)
        => new(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes("HomeMedia/KinoPub/imap-credentials/v1")), 16);

    static AesGcm SharedCipher(string secret)
        => new(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes("HomeMedia/KinoPub/shared-credentials/v1")), 16);

    static byte[] BuildSharedAad(string login)
        => Encoding.UTF8.GetBytes($"kp-shared:{login}");

    internal static SharedCredentials LoadSharedCredentials()
    {
        string raw = HomeDb.Get(SharedCredsKey);
        if (string.IsNullOrWhiteSpace(raw)) return new SharedCredentials();
        try { return JsonConvert.DeserializeObject<SharedCredentials>(raw) ?? new SharedCredentials(); }
        catch { return new SharedCredentials(); }
    }

    internal static string SealSharedPassword(string secret, string login, string password)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < 32 || string.IsNullOrEmpty(login) || string.IsNullOrEmpty(password)) return null;
        byte[] plain = Encoding.UTF8.GetBytes(password);
        try
        {
            byte[] box = new byte[28 + plain.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0, 12));
            using var cipher = SharedCipher(secret);
            cipher.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(28), box.AsSpan(12, 16), BuildSharedAad(login));
            return Convert.ToBase64String(box);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static (string Login, string Password) OpenSharedCredentials(string secret)
    {
        if (secret == null || secret.Length < 32) return (null, null);
        var sc = LoadSharedCredentials();
        string login = (sc.Login ?? "").Trim();
        if (string.IsNullOrEmpty(login) || string.IsNullOrEmpty(sc.SealedPassword)) return (null, null);
        byte[] plain = null;
        try
        {
            byte[] box = Convert.FromBase64String(sc.SealedPassword);
            if (box.Length <= 28) return (null, null);
            plain = new byte[box.Length - 28];
            using var cipher = SharedCipher(secret);
            cipher.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), plain, BuildSharedAad(login));
            return (login, Encoding.UTF8.GetString(plain));
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return (null, null); }
        finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); }
    }

    internal static bool HasSharedCredentials(string secret)
        => OpenSharedCredentials(secret).Password != null;

    internal static (string Login, string Password, bool IsShared) ResolveSlotCredentials(string secret, string device)
    {
        var (sharedLogin, sharedPass) = OpenSharedCredentials(secret);
        if (!string.IsNullOrEmpty(sharedLogin) && !string.IsNullOrEmpty(sharedPass))
            return (sharedLogin, sharedPass, true);
        if (string.IsNullOrEmpty(device)) return (null, null, false);
        var devCreds = KpChromeCredentials.Open(secret, device, KpChromeBindings.ReadCredentials(device));
        string dl = (string)devCreds?["login"];
        string dp = (string)devCreds?["password"];
        return !string.IsNullOrEmpty(dl) && !string.IsNullOrEmpty(dp) ? (dl, dp, false) : (null, null, false);
    }

    internal static (int StatusCode, JObject Body) SaveSharedCredentials(JObject input)
    {
        if (input == null) return (400, new JObject { ["error"] = "bad_request" });
        if ((bool?)input["clear"] == true)
        {
            HomeDb.Set(SharedCredsKey, "");
            return (200, PublicStatus());
        }
        string secret = GetSecret();
        if (string.IsNullOrEmpty(secret) || secret.Length < 32)
            return (503, new JObject { ["error"] = "chrome_session_unavailable" });
        string login = ((string)input["login"] ?? "").Trim();
        string password = (string)input["password"] ?? "";
        if (login.Length is < 1 or > 256) return (400, new JObject { ["error"] = "bad_credentials" });
        if (password.Length > 256) return (400, new JObject { ["error"] = "bad_credentials" });

        var prev = LoadSharedCredentials();
        string sealedPass;
        if (!string.IsNullOrEmpty(password))
        {
            sealedPass = SealSharedPassword(secret, login, password);
        }
        else
        {
            if ((prev.Login ?? "").Trim() != login || !HasSharedCredentials(secret))
                return (400, new JObject { ["error"] = "password_required" });
            sealedPass = prev.SealedPassword;
        }
        HomeDb.Set(SharedCredsKey, JsonConvert.SerializeObject(new SharedCredentials { Login = login, SealedPassword = sealedPass }));
        if (!string.IsNullOrEmpty(password))
        {
            lock (StateLock)
            {
                EnsureBootCheckedLocked();
                if (breakerCache.Tripped && breakerCache.Reason == "login_rejected")
                {
                    breakerCache.Tripped = false;
                    breakerCache.Reason = null;
                    breakerCache.Slot = null;
                    breakerCache.Until = 0;
                    breakerCache.TransientStreak = 0;
                    SaveBreakerLocked(breakerCache);
                }
            }
        }
        return (200, PublicStatus());
    }

    static byte[] BuildAad(string host, int port, string mail)
        => Encoding.UTF8.GetBytes($"imap:{host}:{port}:{mail}");

    internal static string SealAppPassword(string secret, string host, int port, string mail, string appPassword)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length < 32 || string.IsNullOrEmpty(appPassword)) return null;
        byte[] plain = Encoding.UTF8.GetBytes(appPassword);
        try
        {
            byte[] box = new byte[28 + plain.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0, 12));
            using var cipher = Cipher(secret);
            cipher.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(28), box.AsSpan(12, 16), BuildAad(host, port, mail));
            return Convert.ToBase64String(box);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static string OpenAppPassword(string secret, ImapConfig cfg)
    {
        if (cfg == null || secret == null || secret.Length < 32 || string.IsNullOrEmpty(cfg.SealedApp)) return null;
        string host = KpImapClient.NormalizeHost(cfg.Host);
        string mail = KpImapClient.NormalizeMail(cfg.Mail);
        if (host == null || mail == null || !KpImapClient.IsAllowedTlsPort(cfg.Port)) return null;
        byte[] plain = null;
        try
        {
            byte[] box = Convert.FromBase64String(cfg.SealedApp);
            if (box.Length <= 28) return null;
            plain = new byte[box.Length - 28];
            using var cipher = Cipher(secret);
            cipher.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), plain, BuildAad(host, cfg.Port, mail));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception e) when (e is FormatException or CryptographicException) { return null; }
        finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); }
    }

    internal static ImapConfig LoadConfig()
    {
        string raw = HomeDb.Get(ConfigKey);
        if (string.IsNullOrWhiteSpace(raw)) return new ImapConfig();
        try { return JsonConvert.DeserializeObject<ImapConfig>(raw) ?? new ImapConfig(); }
        catch { return new ImapConfig(); }
    }

    static void PersistConfig(ImapConfig cfg)
        => HomeDb.Set(ConfigKey, JsonConvert.SerializeObject(cfg));

    internal static BreakerState LoadBreaker()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            return CloneBreaker(breakerCache);
        }
    }

    static void EnsureBootCheckedLocked()
    {
        if (bootChecked) return;
        bootChecked = true;
        string raw = HomeDb.Get(BreakerKey);
        BreakerState st = null;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            try { st = JsonConvert.DeserializeObject<BreakerState>(raw); } catch { }
        }
        st ??= new BreakerState();
        st.SuccessAt ??= new List<long>();
        st.SlotSuccessAt ??= new Dictionary<string, long>();
        if (!string.IsNullOrEmpty(st.InFlightSlot))
        {
            long now = HomeDb.Now();
            st.Tripped = true;
            st.Reason = "in_flight_interrupted";
            st.Slot = st.InFlightSlot;
            st.TrippedAt = now;
            st.Until = Math.Max(st.Until, now + 15 * 60_000L);
            st.InFlightSlot = null;
            st.InFlightAt = 0;
            SaveBreakerLocked(st);
        }
        breakerCache = st;
    }

    static void SaveBreakerLocked(BreakerState st)
    {
        breakerCache = st;
        HomeDb.Set(BreakerKey, JsonConvert.SerializeObject(st));
    }

    static BreakerState CloneBreaker(BreakerState st)
        => JsonConvert.DeserializeObject<BreakerState>(JsonConvert.SerializeObject(st));

    internal static JObject PublicStatus()
    {
        var cfg = LoadConfig();
        string secret = GetSecret();
        bool hasApp = OpenAppPassword(secret, cfg) != null;
        bool configured = cfg.Enabled
            && hasApp
            && KpImapClient.NormalizeHost(cfg.Host) != null
            && KpImapClient.IsAllowedTlsPort(cfg.Port)
            && KpImapClient.NormalizeMail(cfg.Mail) != null;

        var br = RefreshBreakerWindow();
        string curSlot;
        lock (StateLock) curSlot = runningSlot;

        var shared = LoadSharedCredentials();
        bool hasKpPassword = HasSharedCredentials(secret);

        return new JObject
        {
            ["enabled"] = cfg.Enabled,
            ["host"] = cfg.Host ?? "imap.yandex.ru",
            ["port"] = cfg.Port > 0 ? cfg.Port : DefaultPort,
            ["mail"] = cfg.Mail ?? "",
            ["has_app"] = hasApp,
            ["configured"] = configured,
            ["kp_login"] = shared.Login ?? "",
            ["has_kp_password"] = hasKpPassword,
            ["running"] = curSlot != null,
            ["current_slot"] = curSlot,
            ["breaker"] = new JObject
            {
                ["tripped"] = br.Tripped,
                ["reason"] = br.Reason,
                ["slot"] = br.Slot,
                ["tripped_at"] = br.TrippedAt,
                ["until"] = br.Until,
                ["transient_streak"] = br.TransientStreak
            },
            ["last_result"] = br.LastResult
        };
    }

    static BreakerState RefreshBreakerWindow()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            long now = HomeDb.Now();
            if (breakerCache.Tripped && breakerCache.Until > 0 && now >= breakerCache.Until)
            {
                breakerCache.Tripped = false;
                breakerCache.Reason = null;
                breakerCache.Slot = null;
                breakerCache.Until = 0;
                breakerCache.TransientStreak = 0;
                SaveBreakerLocked(breakerCache);
            }
            return CloneBreaker(breakerCache);
        }
    }

    internal static (int StatusCode, JObject Body) SaveConfig(JObject input)
    {
        if (input == null) return (400, new JObject { ["error"] = "bad_request" });
        string secret = GetSecret();
        if (string.IsNullOrEmpty(secret) || secret.Length < 32)
            return (503, new JObject { ["error"] = "chrome_session_unavailable" });

        bool enabled = (bool?)input["enabled"] ?? false;
        string rawHost = (string)input["host"] ?? "imap.yandex.ru";
        int port = (int?)input["port"] ?? DefaultPort;
        string rawMail = (string)input["mail"] ?? "";
        string appPassword = (string)input["app_password"] ?? "";

        string normHost = KpImapClient.NormalizeHost(rawHost);
        if (normHost == null) return (400, new JObject { ["error"] = "imap_host_invalid" });
        if (!KpImapClient.IsAllowedTlsPort(port)) return (400, new JObject { ["error"] = "implicit_tls_required" });
        string normMail = KpImapClient.NormalizeMail(rawMail);
        if (normMail == null) return (400, new JObject { ["error"] = "imap_mail_invalid" });
        if (!string.IsNullOrEmpty(appPassword) && appPassword.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
            return (400, new JObject { ["error"] = "imap_app_invalid" });

        var prev = LoadConfig();
        string prevHost = KpImapClient.NormalizeHost(prev.Host);
        string prevMail = KpImapClient.NormalizeMail(prev.Mail);
        bool identityChanged = prevHost != normHost || prev.Port != port || prevMail != normMail;

        string sealedApp;
        if (!string.IsNullOrEmpty(appPassword))
        {
            sealedApp = SealAppPassword(secret, normHost, port, normMail, appPassword);
        }
        else
        {
            if (identityChanged)
                return (400, new JObject { ["error"] = "app_password_required" });
            if (OpenAppPassword(secret, prev) == null)
                return (400, new JObject { ["error"] = "app_password_required" });
            sealedApp = prev.SealedApp;
        }

        var next = new ImapConfig
        {
            Enabled = enabled,
            Host = normHost,
            Port = port,
            Mail = normMail,
            SealedApp = sealedApp,
            SenderDomains = prev.SenderDomains
        };
        PersistConfig(next);
        OnConfigSaved();
        return (200, PublicStatus());
    }

    internal static async Task<(int StatusCode, JObject Body)> TestConfigAsync(JObject input, CancellationToken ct)
    {
        string secret = GetSecret();
        if (string.IsNullOrEmpty(secret) || secret.Length < 32)
            return (503, new JObject { ["error"] = "chrome_session_unavailable" });

        string host, mail, pass;
        int port;
        bool hasBodyFields = input != null && (input["host"] != null || input["port"] != null || input["mail"] != null || input["app_password"] != null);
        if (!hasBodyFields)
        {
            var cfg = LoadConfig();
            host = KpImapClient.NormalizeHost(cfg.Host);
            port = cfg.Port > 0 ? cfg.Port : DefaultPort;
            mail = KpImapClient.NormalizeMail(cfg.Mail);
            pass = OpenAppPassword(secret, cfg);
            if (host == null || mail == null || pass == null)
                return (400, new JObject { ["error"] = "imap_not_configured" });
        }
        else
        {
            // B3: never decrypt stored app_password for a host/mail supplied in the request body.
            host = KpImapClient.NormalizeHost((string)input["host"]);
            port = (int?)input["port"] ?? DefaultPort;
            mail = KpImapClient.NormalizeMail((string)input["mail"]);
            pass = (string)input["app_password"];
            if (host == null) return (400, new JObject { ["error"] = "imap_host_invalid" });
            if (!KpImapClient.IsAllowedTlsPort(port)) return (400, new JObject { ["error"] = "implicit_tls_required" });
            if (mail == null) return (400, new JObject { ["error"] = "imap_mail_invalid" });
            if (string.IsNullOrEmpty(pass) || pass.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                return (400, new JObject { ["error"] = "app_password_required" });
        }

        try
        {
            await using var sess = await ConnectImapAsync(host, port, mail, pass, ct).ConfigureAwait(false);
            var (uidNext, uidValidity) = await sess.ExamineAsync("INBOX", ct).ConfigureAwait(false);
            return (200, new JObject { ["ok"] = true, ["uid_next"] = uidNext, ["uid_validity"] = uidValidity });
        }
        catch (ImapAuthException e) { return (401, new JObject { ["error"] = e.Message }); }
        catch (ImapTransientException e) { return (502, new JObject { ["error"] = e.Message }); }
        catch (OperationCanceledException) { return (504, new JObject { ["error"] = "imap_timeout" }); }
        catch { return (502, new JObject { ["error"] = "imap_connect_error" }); }
    }

    internal static void ResetBreakerAll()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            breakerCache.Tripped = false;
            breakerCache.Reason = null;
            breakerCache.Slot = null;
            breakerCache.TrippedAt = 0;
            breakerCache.Until = 0;
            breakerCache.TransientStreak = 0;
            breakerCache.SlotSuccessAt?.Clear();
            SaveBreakerLocked(breakerCache);
        }
    }

    internal static void OnConfigSaved()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            if (breakerCache.Tripped && breakerCache.Reason is "imap_auth_failed" or "code_timeout")
            {
                breakerCache.Tripped = false;
                breakerCache.Reason = null;
                breakerCache.Slot = null;
                breakerCache.Until = 0;
                breakerCache.TransientStreak = 0;
                SaveBreakerLocked(breakerCache);
            }
        }
    }

    internal static void OnManualSignInActive()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            if (breakerCache.Tripped && breakerCache.Reason is not ("imap_auth_failed" or "login_rejected"))
            {
                breakerCache.Tripped = false;
                breakerCache.Reason = null;
                breakerCache.Slot = null;
                breakerCache.Until = 0;
                breakerCache.TransientStreak = 0;
                SaveBreakerLocked(breakerCache);
            }
        }
    }

    internal static bool TryEnterManualGate(out string error)
    {
        if (!GlobalGate.Wait(0))
        {
            error = "imap_running";
            return false;
        }
        error = null;
        return true;
    }

    internal static void LeaveManualGate()
    {
        lock (StateLock) lastAttemptEndedAt = HomeDb.Now();
        GlobalGate.Release();
    }

    internal static bool CancelActive()
    {
        lock (StateLock)
        {
            if (activeCts == null || runningSlot == null) return false;
            try { activeCts.Cancel(); } catch { }
            return true;
        }
    }

    internal static void TrySchedule(string slot, int delayMs = 0)
    {
        if (HomeDb.SandboxId != null || string.IsNullOrEmpty(slot)) return;
        var cfg = LoadConfig();
        if (!cfg.Enabled) return;
        string secret = GetSecret();
        if (OpenAppPassword(secret, cfg) == null) return;
        var br = RefreshBreakerWindow();
        if (br.Tripped) return;

        var binding = KpChromeBindings.Read(slot);
        if (binding?.Device == null || !binding.AutoMode || KpBrowser.CaptureState(binding) != "login_required" || !HasSlotCredentials(binding))
            return;

        if (br.SlotSuccessAt != null && br.SlotSuccessAt.TryGetValue(slot, out long lastOk)
            && HomeDb.Now() - lastOk < SessionThrashWindowMs)
        {
            TripBreaker("session_thrash", slot, untilMs: 0);
            return;
        }

        if (SlotCooldownUntil.TryGetValue(slot, out long cd) && HomeDb.Now() < cd) return;

        lock (StateLock)
        {
            EnsureConsumerStartedLocked();
            if (runningSlot == slot || !QueuedSlots.Add(slot)) return;
        }
        if (delayMs > 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(delayMs).ConfigureAwait(false);
                Queue.Writer.TryWrite(new QueuedJob(slot, 0));
            });
        }
        else
        {
            Queue.Writer.TryWrite(new QueuedJob(slot, 0));
        }
    }

    internal static (int StatusCode, JObject Body) EnqueueManual(string slot, long revision)
    {
        if (HomeDb.SandboxId != null) return (404, new JObject { ["error"] = "not_found" });
        var cfg = LoadConfig();
        string secret = GetSecret();
        if (!cfg.Enabled || OpenAppPassword(secret, cfg) == null)
            return (409, new JObject { ["error"] = "imap_not_configured" });
        var br = RefreshBreakerWindow();
        if (br.Tripped)
            return (409, new JObject { ["error"] = "imap_breaker_tripped", ["reason"] = br.Reason });

        var binding = KpChromeBindings.Read(slot);
        if (binding?.Device == null) return (409, new JObject { ["error"] = "chrome_slot_unassigned" });
        if (binding.Revision != revision) return (409, new JObject { ["error"] = "binding_conflict" });
        if (KpBrowser.CaptureState(binding) != "login_required")
            return (409, new JObject { ["error"] = "recovery_not_needed" });
        if (!HasSlotCredentials(binding))
            return (409, new JObject { ["error"] = "credentials_required" });

        lock (StateLock)
        {
            EnsureConsumerStartedLocked();
            if (runningSlot == slot || !QueuedSlots.Add(slot))
                return (409, new JObject { ["error"] = "imap_already_queued" });
        }
        Queue.Writer.TryWrite(new QueuedJob(slot, 0));
        return (202, new JObject { ["queued"] = true, ["slot"] = slot });
    }

    static void EnsureConsumerStartedLocked()
    {
        if (consumerStarted) return;
        consumerStarted = true;
        _ = Task.Run(ConsumerLoopAsync);
    }

    static async Task ConsumerLoopAsync()
    {
        await foreach (var job in Queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                await ProcessJobAsync(job).ConfigureAwait(false);
            }
            catch { }
        }
    }

    static async Task ProcessJobAsync(QueuedJob job)
    {
        string slot = job.Slot;
        bool dequeued = false;
        try
        {
            await GlobalGate.WaitAsync().ConfigureAwait(false);
            try
            {
                long waitMs;
                lock (StateLock)
                    waitMs = lastAttemptEndedAt > 0 ? (lastAttemptEndedAt + InterSlotPauseMs) - HomeDb.Now() : 0;
                if (waitMs > 0)
                    await Task.Delay((int)Math.Min(waitMs, InterSlotPauseMs)).ConfigureAwait(false);

                var br = RefreshBreakerWindow();
                if (br.Tripped) return;

                var cfg = LoadConfig();
                string secret = GetSecret();
                string imapPass = OpenAppPassword(secret, cfg);
                if (!cfg.Enabled || imapPass == null) return;

                if (!CheckBudget(br, out long budgetUntil))
                {
                    TripBreaker("budget_exceeded", slot, budgetUntil);
                    return;
                }

                var (binding, worker, busyErr) = TryAcquireSlotForImap(slot);
                if (busyErr != null)
                {
                    if (busyErr == "chrome_busy" && job.BusyRetries < 3)
                    {
                        lock (StateLock) QueuedSlots.Remove(slot);
                        dequeued = true;
                        _ = Task.Run(async () =>
                        {
                            await Task.Delay(15_000).ConfigureAwait(false);
                            lock (StateLock)
                            {
                                if (!QueuedSlots.Add(slot)) return;
                            }
                            Queue.Writer.TryWrite(new QueuedJob(slot, job.BusyRetries + 1));
                        });
                    }
                    return;
                }

                CancellationTokenSource cts = null;
                try
                {
                    var (kpLogin, kpPass, isShared) = ResolveSlotCredentials(secret, binding.Device);
                    if (string.IsNullOrEmpty(kpLogin) || string.IsNullOrEmpty(kpPass))
                        return;

                    cts = new CancellationTokenSource(TaskTimeoutMs);
                    lock (StateLock)
                    {
                        runningSlot = slot;
                        activeCts = cts;
                        QueuedSlots.Remove(slot);
                        dequeued = true;
                    }

                    await ExecuteSingleRecoveryAsync(binding, worker, secret, cfg, imapPass, kpLogin, kpPass, cts.Token, isShared).ConfigureAwait(false);
                }
                finally
                {
                    ReleaseSlotForImap(slot);
                    ClearInFlight();
                    lock (StateLock)
                    {
                        runningSlot = null;
                        activeCts = null;
                        lastAttemptEndedAt = HomeDb.Now();
                    }
                    cts?.Dispose();
                    SlotCooldownUntil[slot] = HomeDb.Now() + PerSlotCooldownMs;
                }
            }
            finally
            {
                GlobalGate.Release();
            }
        }
        finally
        {
            if (!dequeued)
            {
                lock (StateLock) QueuedSlots.Remove(slot);
            }
        }
    }

    static bool CheckBudget(BreakerState br, out long untilMs)
    {
        long now = HomeDb.Now();
        var recentDay = (br.SuccessAt ?? new List<long>()).Where(t => now - t < 86_400_000L).OrderBy(t => t).ToList();
        var recentHour = recentDay.Where(t => now - t < 3_600_000L).ToList();
        if (recentHour.Count >= MaxHourlySuccesses)
        {
            untilMs = recentHour[0] + 3_600_000L;
            return false;
        }
        if (recentDay.Count >= MaxDailySuccesses)
        {
            untilMs = recentDay[0] + 86_400_000L;
            return false;
        }
        untilMs = 0;
        return true;
    }

    internal static async Task ExecuteSingleRecoveryAsync(
        KpChromeBindings.Binding binding, string worker, string secret,
        ImapConfig cfg, string imapPass, string kpLogin, string kpPass,
        CancellationToken ct, bool isShared = false)
    {
        string slot = binding.Slot;
        string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{binding.Slot}\n{binding.Device}\n{binding.Revision}"))).ToLowerInvariant();
        string normHost = KpImapClient.NormalizeHost(cfg.Host);
        string normMail = KpImapClient.NormalizeMail(cfg.Mail);
        string[] allowedDomains = KpImapClient.NormalizeAllowedDomains(cfg.SenderDomains);

        // B2: clear stale challenge before baseline.
        var (pStatus, pBody) = await CallWorkerSessionAsync(worker, secret, new JObject
        {
            ["owner"] = owner,
            ["action"] = "pending"
        }, ct).ConfigureAwait(false);
        if (pStatus == 202 && (string)pBody?["state"] == "code_required" && (string)pBody?["challenge"] is string oldChallenge)
        {
            await TryCancelWorkerAsync(worker, secret, owner, oldChallenge).ConfigureAwait(false);
        }

        // Step 0: IMAP baseline BEFORE touching KinoPub.
        KpImapClient.Session imap = null;
        long inboxBaselineUid, inboxUidValidity;
        string junkBox = null;
        long junkBaselineUid = 0, junkUidValidity = 0;
        DateTimeOffset baselineUtc = DateTimeOffset.UtcNow;

        try
        {
            imap = await ConnectImapAsync(normHost, cfg.Port, normMail, imapPass, ct).ConfigureAwait(false);
            (inboxBaselineUid, inboxUidValidity) = await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
            junkBox = await imap.FindJunkMailboxAsync(ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(junkBox))
            {
                (junkBaselineUid, junkUidValidity) = await imap.ExamineAsync(junkBox, ct).ConfigureAwait(false);
                await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
            }
        }
        catch (ImapAuthException)
        {
            if (imap != null) await imap.DisposeAsync().ConfigureAwait(false);
            TripBreaker("imap_auth_failed", slot, untilMs: 0);
            return;
        }
        catch (OperationCanceledException)
        {
            if (imap != null) await imap.DisposeAsync().ConfigureAwait(false);
            RecordTransient("imap_cancelled", slot);
            return;
        }
        catch
        {
            if (imap != null) await imap.DisposeAsync().ConfigureAwait(false);
            RecordTransient("imap_connect_error", slot);
            return;
        }

        try
        {
            SetInFlight(slot);

            // Step 1: submit credentials to KinoPub via worker.
            int sStatus;
            JObject sBody;
            try
            {
                (sStatus, sBody) = await CallWorkerSessionAsync(worker, secret, new JObject
                {
                    ["owner"] = owner,
                    ["action"] = "start",
                    ["login"] = kpLogin,
                    ["password"] = kpPass,
                    ["prepare_4k"] = binding.MaxHeight == 2160
                }, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                RecordTransient("imap_cancelled", slot);
                return;
            }
            catch (OperationCanceledException)
            {
                TripBreaker("start_timeout", slot, untilMs: HomeDb.Now() + 15 * 60_000L);
                return;
            }
            catch
            {
                RecordTransient("browser_unavailable", slot);
                return;
            }

            string state = (string)sBody?["state"];
            string err = (string)sBody?["error"];
            bool submitted = (bool?)sBody?["submitted"] == true;

            if (sStatus == 200 && state == "active")
            {
                int? days = ParseDays(sBody);
                KpChromeBindings.Observe(binding, "active", days);
                RecordSuccess(slot);
                return;
            }
            if (err == "login_rejected")
            {
                if (submitted && !isShared) KpChromeBindings.ForgetCredentials(binding.Device);
                TripBreaker("login_rejected", slot, untilMs: 0);
                return;
            }
            if (sStatus == 429 || err == "login_limit")
            {
                TripBreaker("login_limit", slot, untilMs: HomeDb.Now() + 30 * 60_000L);
                return;
            }
            if (state != "code_required" || (string)sBody?["challenge"] is not string challenge)
            {
                RecordTransient(err ?? "worker_error", slot);
                return;
            }
            if (!submitted)
            {
                await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                RecordTransient("stale_challenge", slot);
                return;
            }

            // Step 2: poll IMAP for verification code.
            DateTimeOffset challengeAt = DateTimeOffset.UtcNow;
            DateTimeOffset pollDeadline = challengeAt.AddMilliseconds(Math.Min(PollTimeoutMs, ChallengeMarginMs));
            string code = null;

            while (DateTimeOffset.UtcNow < pollDeadline && !ct.IsCancellationRequested)
            {
                try
                {
                    code = await TryPollInboxAndJunkAsync(
                        imap, inboxBaselineUid, inboxUidValidity,
                        junkBox, junkBaselineUid, junkUidValidity,
                        baselineUtc, allowedDomains, ct).ConfigureAwait(false);
                    if (code != null) break;
                }
                catch (ImapAmbiguousCodeException)
                {
                    await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                    TripBreaker("code_ambiguous", slot, untilMs: 0);
                    return;
                }
                catch (ImapTransientException te)
                {
                    if (te.Message == "uidvalidity_changed")
                    {
                        await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                        RecordTransient("uidvalidity_changed", slot);
                        return;
                    }
                    // Try reconnecting IMAP once if socket dropped mid-poll.
                    try { await imap.DisposeAsync().ConfigureAwait(false); } catch { }
                    imap = null;
                    try
                    {
                        imap = await ConnectImapAsync(normHost, cfg.Port, normMail, imapPass, ct).ConfigureAwait(false);
                        var (_, curInboxVal) = await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
                        if (curInboxVal != inboxUidValidity)
                        {
                            await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                            RecordTransient("uidvalidity_changed", slot);
                            return;
                        }
                    }
                    catch
                    {
                        await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                        RecordTransient("imap_connect_error", slot);
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                try { await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            if (code == null)
            {
                await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                if (ct.IsCancellationRequested) RecordTransient("imap_cancelled", slot);
                else TripBreaker("code_timeout", slot, untilMs: HomeDb.Now() + 30 * 60_000L);
                return;
            }

            // Step 3: verify revision didn't change before submitting code.
            if (!IsSlotRevisionCurrent(slot, binding.Revision))
            {
                await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                RecordTransient("binding_conflict", slot);
                return;
            }

            int cStatus;
            JObject cBody;
            try
            {
                (cStatus, cBody) = await CallWorkerSessionAsync(worker, secret, new JObject
                {
                    ["owner"] = owner,
                    ["action"] = "code",
                    ["challenge"] = challenge,
                    ["code"] = code,
                    ["prepare_4k"] = binding.MaxHeight == 2160
                }, ct).ConfigureAwait(false);
            }
            catch
            {
                await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                RecordTransient(ct.IsCancellationRequested ? "imap_cancelled" : "code_submit_failed", slot);
                return;
            }

            string cState = (string)cBody?["state"];
            string cErr = (string)cBody?["error"];
            if (cStatus == 200 && cState == "active")
            {
                int? days = ParseDays(cBody);
                KpChromeBindings.Observe(binding, "active", days);
                RecordSuccess(slot);
                return;
            }
            if (cErr == "code_rejected" || cErr == "challenge_expired")
            {
                if ((bool?)cBody?["can_retry"] == true)
                    await TryCancelWorkerAsync(worker, secret, owner, challenge).ConfigureAwait(false);
                TripBreaker(cErr, slot, untilMs: 0);
                return;
            }
            RecordTransient(cErr ?? "code_submit_failed", slot);
        }
        finally
        {
            if (imap != null)
            {
                try { await imap.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    static async Task<string> TryPollInboxAndJunkAsync(
        KpImapClient.Session imap,
        long inboxBaseUid, long inboxVal,
        string junkBox, long junkBaseUid, long junkVal,
        DateTimeOffset baselineUtc, string[] allowedDomains, CancellationToken ct)
    {
        string code = await PollSingleMailboxAsync(imap, "INBOX", inboxBaseUid, inboxVal, baselineUtc, allowedDomains, ct).ConfigureAwait(false);
        if (code != null) return code;
        if (!string.IsNullOrEmpty(junkBox))
        {
            code = await PollSingleMailboxAsync(imap, junkBox, junkBaseUid, junkVal, baselineUtc, allowedDomains, ct).ConfigureAwait(false);
            await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
        }
        return code;
    }

    static async Task<string> PollSingleMailboxAsync(
        KpImapClient.Session imap, string mailbox, long baseUid, long expectedValidity,
        DateTimeOffset baselineUtc, string[] allowedDomains, CancellationToken ct)
    {
        if (!string.Equals(mailbox, "INBOX", StringComparison.Ordinal))
        {
            var (_, val) = await imap.ExamineAsync(mailbox, ct).ConfigureAwait(false);
            if (val != expectedValidity) throw new ImapTransientException("uidvalidity_changed");
        }
        var uids = await imap.SearchNewUidsAsync(baseUid, ct).ConfigureAwait(false);
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        foreach (long uid in uids)
        {
            var (internalDate, rawMsg) = await imap.FetchMessageAsync(uid, ct).ConfigureAwait(false);
            string code = KpImapClient.TryExtractVerificationCode(rawMsg, internalDate, baselineUtc, nowUtc, allowedDomains);
            if (code != null) return code;
        }
        return null;
    }

    internal static async Task<(int Status, JObject Body)> CallWorkerSessionAsync(string worker, string secret, JObject payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, worker + "/v1/session");
        req.Headers.Add("X-Kp-Session-Key", secret);
        req.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");
        using var resp = await SendWorkerSessionAsync(req, ct).ConfigureAwait(false);
        string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        JObject json = null;
        try { json = JObject.Parse(text); } catch { }
        return ((int)resp.StatusCode, json);
    }

    internal static async Task TryCancelWorkerAsync(string worker, string secret, string owner, string challenge)
    {
        try
        {
            using var cancelCts = new CancellationTokenSource(5000);
            await CallWorkerSessionAsync(worker, secret, new JObject
            {
                ["owner"] = owner,
                ["action"] = "cancel",
                ["challenge"] = challenge
            }, cancelCts.Token).ConfigureAwait(false);
        }
        catch { }
    }

    internal static int? ParseDays(JObject body)
        => body?["subscription_days"]?.Type == JTokenType.Integer
            && int.TryParse(body["subscription_days"].ToString(), out int d) ? d : null;

    static void SetInFlight(string slot)
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            breakerCache.InFlightSlot = slot;
            breakerCache.InFlightAt = HomeDb.Now();
            SaveBreakerLocked(breakerCache);
        }
    }

    static void ClearInFlight()
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            if (breakerCache.InFlightSlot != null)
            {
                breakerCache.InFlightSlot = null;
                breakerCache.InFlightAt = 0;
                SaveBreakerLocked(breakerCache);
            }
        }
    }

    internal sealed class ManualImapSession : IAsyncDisposable
    {
        public KpImapClient.Session Imap;
        public string Slot, Host, Mail, Pass;
        public int Port;
        public long InboxBaseUid, InboxValidity, JunkBaseUid, JunkValidity;
        public string JunkBox;
        public DateTimeOffset BaselineUtc;
        public string[] AllowedDomains;

        public async ValueTask DisposeAsync()
        {
            if (Imap != null)
            {
                try { await Imap.DisposeAsync().ConfigureAwait(false); } catch { }
                Imap = null;
            }
        }
    }

    internal static async Task<(ManualImapSession Session, bool AuthFailed)> TryOpenManualSessionAsync(string slot, CancellationToken ct)
    {
        if (HomeDb.SandboxId != null || string.IsNullOrEmpty(slot)) return (null, false);
        var cfg = LoadConfig();
        if (!cfg.Enabled) return (null, false);
        string secret = GetSecret();
        string imapPass = OpenAppPassword(secret, cfg);
        if (imapPass == null) return (null, false);
        if (RefreshBreakerWindow().Tripped) return (null, false);

        string normHost = KpImapClient.NormalizeHost(cfg.Host);
        string normMail = KpImapClient.NormalizeMail(cfg.Mail);
        if (normHost == null || normMail == null || !KpImapClient.IsAllowedTlsPort(cfg.Port)) return (null, false);

        KpImapClient.Session imap = null;
        try
        {
            imap = await ConnectImapAsync(normHost, cfg.Port, normMail, imapPass, ct).ConfigureAwait(false);
            var (inboxBase, inboxVal) = await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
            string junkBox = await imap.FindJunkMailboxAsync(ct).ConfigureAwait(false);
            long junkBase = 0, junkVal = 0;
            if (!string.IsNullOrEmpty(junkBox))
            {
                (junkBase, junkVal) = await imap.ExamineAsync(junkBox, ct).ConfigureAwait(false);
                await imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
            }
            return (new ManualImapSession
            {
                Imap = imap,
                Slot = slot,
                Host = normHost,
                Port = cfg.Port,
                Mail = normMail,
                Pass = imapPass,
                InboxBaseUid = inboxBase,
                InboxValidity = inboxVal,
                JunkBox = junkBox,
                JunkBaseUid = junkBase,
                JunkValidity = junkVal,
                BaselineUtc = DateTimeOffset.UtcNow,
                AllowedDomains = KpImapClient.NormalizeAllowedDomains(cfg.SenderDomains)
            }, false);
        }
        catch (ImapAuthException)
        {
            if (imap != null) { try { await imap.DisposeAsync().ConfigureAwait(false); } catch { } }
            TripBreaker("imap_auth_failed", slot, untilMs: 0);
            return (null, true);
        }
        catch
        {
            if (imap != null) { try { await imap.DisposeAsync().ConfigureAwait(false); } catch { } }
            return (null, false);
        }
    }

    internal static async Task<(string Code, bool TimedOut, bool Ambiguous)> PollManualCodeAsync(
        ManualImapSession sess, int timeoutMs, CancellationToken ct)
    {
        if (sess == null || sess.Imap == null) return (null, false, false);
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            try
            {
                string code = await TryPollInboxAndJunkAsync(
                    sess.Imap, sess.InboxBaseUid, sess.InboxValidity,
                    sess.JunkBox, sess.JunkBaseUid, sess.JunkValidity,
                    sess.BaselineUtc, sess.AllowedDomains, ct).ConfigureAwait(false);
                if (code != null) return (code, false, false);
            }
            catch (ImapAmbiguousCodeException)
            {
                return (null, false, true);
            }
            catch (ImapTransientException te)
            {
                if (te.Message == "uidvalidity_changed") return (null, false, false);
                try { await sess.Imap.DisposeAsync().ConfigureAwait(false); } catch { }
                sess.Imap = null;
                try
                {
                    sess.Imap = await ConnectImapAsync(sess.Host, sess.Port, sess.Mail, sess.Pass, ct).ConfigureAwait(false);
                    var (_, curVal) = await sess.Imap.ExamineAsync("INBOX", ct).ConfigureAwait(false);
                    if (curVal != sess.InboxValidity) return (null, false, false);
                }
                catch
                {
                    return (null, false, false);
                }
            }
            catch (OperationCanceledException)
            {
                return (null, false, false);
            }
            try { await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return (null, false, false); }
        }
        return (null, !ct.IsCancellationRequested, false);
    }

    internal static void TripBreaker(string reason, string slot, long untilMs)
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            long now = HomeDb.Now();
            breakerCache.Tripped = true;
            breakerCache.Reason = reason;
            breakerCache.Slot = slot;
            breakerCache.TrippedAt = now;
            breakerCache.Until = untilMs;
            breakerCache.TransientStreak = 0;
            breakerCache.LastResult = new JObject { ["ok"] = false, ["reason"] = reason, ["slot"] = slot, ["at"] = now };
            SaveBreakerLocked(breakerCache);
        }
    }

    internal static void RecordTransient(string reason, string slot)
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            long now = HomeDb.Now();
            breakerCache.TransientStreak++;
            breakerCache.LastResult = new JObject { ["ok"] = false, ["reason"] = reason, ["slot"] = slot, ["at"] = now };
            if (breakerCache.TransientStreak >= 3)
            {
                breakerCache.Tripped = true;
                breakerCache.Reason = "transient_" + reason;
                breakerCache.Slot = slot;
                breakerCache.TrippedAt = now;
                breakerCache.Until = now + 15 * 60_000L;
                breakerCache.TransientStreak = 0;
            }
            SaveBreakerLocked(breakerCache);
        }
    }

    internal static void RecordSuccess(string slot)
    {
        lock (StateLock)
        {
            EnsureBootCheckedLocked();
            long now = HomeDb.Now();
            breakerCache.TransientStreak = 0;
            breakerCache.SuccessAt ??= new List<long>();
            breakerCache.SuccessAt.Add(now);
            breakerCache.SuccessAt = breakerCache.SuccessAt.Where(t => now - t < 86_400_000L).ToList();
            breakerCache.SlotSuccessAt ??= new Dictionary<string, long>();
            breakerCache.SlotSuccessAt[slot] = now;
            breakerCache.LastResult = new JObject { ["ok"] = true, ["reason"] = "active", ["slot"] = slot, ["at"] = now };
            SaveBreakerLocked(breakerCache);
        }
    }
}
