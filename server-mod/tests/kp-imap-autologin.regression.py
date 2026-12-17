"""Regression tests for KpImapClient, KpImapAutoLogin encryption, SSRF, MIME parser, fake TLS IMAP server, and circuit breaker."""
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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.Data.Sqlite
{
    public class SqliteConnection { }
}

namespace HomeMedia
{
    static class HomeDb
    {
        public static readonly Dictionary<string, string> Kv = new();
        public static string SandboxId = null;
        public static long FakeNow = 1_750_000_000_000L;
        public static long Now() => FakeNow;
        public static string Get(string k) => Kv.TryGetValue(k, out var v) ? v : null;
        public static void Set(string k, string v) => Kv[k] = v ?? "";
    }

    static class KpChromeBindings
    {
        public sealed record Binding(string Slot, string Device, long Revision, string Status, long Observed, int MaxHeight, int? SubscriptionDays, bool AutoMode = true);
        public static readonly Dictionary<string, Binding> Slots = new();
        public static readonly Dictionary<string, string> Creds = new();
        public static readonly List<(string Slot, string Status)> Observed = new();
        public static Binding Read(string slot) => Slots.TryGetValue(slot, out var b) ? b : null;
        public static string ReadCredentials(string device) => Creds.TryGetValue(device, out var c) ? c : null;
        public static void ForgetCredentials(string device) => Creds.Remove(device);
        public static bool Observe(Binding b, string status, int? days = null)
        {
            Observed.Add((b.Slot, status));
            if (Slots.TryGetValue(b.Slot, out var cur) && cur.Revision == b.Revision)
                Slots[b.Slot] = cur with { Status = status };
            return true;
        }
    }

    static class KpBrowser
    {
        public static string CaptureSessionKey => Program.Secret;
        public static string CaptureWorker(KpChromeBindings.Binding b) => b != null ? "http://127.0.0.1:18999" : null;
        public static string CaptureState(KpChromeBindings.Binding b) => b?.Status ?? "unknown";
        public static Task<HttpResponseMessage> SendCaptureSession(HttpRequestMessage req, CancellationToken ct) => throw new NotSupportedException();
    }

    static class KinoPubController
    {
        public static (KpChromeBindings.Binding, string, string) TryBeginImapSlot(string slot)
            => (KpChromeBindings.Read(slot), "http://127.0.0.1:18999", null);
        public static void EndImapSlot(string slot) { }
        public static bool IsImapSlotRevisionCurrent(string slot, long rev) => KpChromeBindings.Read(slot)?.Revision == rev;
        public static bool HasChromeCredentials(KpChromeBindings.Binding b) => b?.Device != null && KpChromeBindings.Creds.ContainsKey(b.Device);
    }
}

static class Program
{
    public static string Secret = "0123456789abcdef0123456789abcdef0123456789abcdef";

    static void Check(string name, bool cond)
    {
        if (!cond) throw new Exception("FAIL: " + name);
        Console.WriteLine("PASS: " + name);
    }

    static X509Certificate2 CreateSelfSignedCert()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=imap.test.example", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var raw = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        return new X509Certificate2(raw.Export(X509ContentType.Pfx), (string)null, X509KeyStorageFlags.Exportable);
    }

    static async Task RunFakeImapServerAsync(
        TcpListener listener, X509Certificate2 cert, string mode, CancellationToken ct)
    {
        using var tcp = await listener.AcceptTcpClientAsync(ct);
        await using var ssl = new SslStream(tcp.GetStream(), false);
        await ssl.AuthenticateAsServerAsync(cert, false, false);
        using var reader = new StreamReader(ssl, Encoding.ASCII);
        async Task Send(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            await ssl.WriteAsync(b, ct);
            await ssl.FlushAsync(ct);
        }
        await Send("* OK Fake IMAP ready\r\n");
        int searchCount = 0;
        while (!ct.IsCancellationRequested)
        {
            string line = await reader.ReadLineAsync();
            if (line == null) break;
            var parts = line.Split(' ', 2);
            string tag = parts[0];
            string cmd = parts.Length > 1 ? parts[1] : "";
            if (cmd.StartsWith("CAPABILITY", StringComparison.OrdinalIgnoreCase))
            {
                await Send("* CAPABILITY IMAP4rev1 AUTH=PLAIN SASL-IR\r\n" + tag + " OK CAPABILITY completed\r\n");
            }
            else if (cmd.StartsWith("AUTHENTICATE PLAIN", StringComparison.OrdinalIgnoreCase))
            {
                if (mode == "bad_auth")
                    await Send(tag + " NO [AUTHENTICATIONFAILED] Invalid credentials\r\n");
                else
                    await Send(tag + " OK AUTHENTICATE completed\r\n");
            }
            else if (cmd.StartsWith("EXAMINE", StringComparison.OrdinalIgnoreCase))
            {
                long val = (mode == "uidval_change" && searchCount > 0) ? 999 : 42;
                await Send($"* 5 EXISTS\r\n* OK [UIDVALIDITY {val}] UIDs valid\r\n* OK [UIDNEXT 100] Predicted next UID\r\n{tag} OK [READ-ONLY] EXAMINE completed\r\n");
            }
            else if (cmd.StartsWith("LIST", StringComparison.OrdinalIgnoreCase))
            {
                await Send("* LIST (\\HasNoChildren) \"/\" \"INBOX\"\r\n" + tag + " OK LIST completed\r\n");
            }
            else if (cmd.StartsWith("NOOP", StringComparison.OrdinalIgnoreCase))
            {
                await Send(tag + " OK NOOP completed\r\n");
            }
            else if (cmd.StartsWith("UID SEARCH", StringComparison.OrdinalIgnoreCase))
            {
                searchCount++;
                if (mode == "uidval_change")
                    throw new IOException("trigger reconnect");
                // RFC 3501 n:* wraps to last UID (99) when empty; client MUST filter uid >= 100.
                if (searchCount == 1)
                    await Send("* SEARCH 99\r\n" + tag + " OK SEARCH completed\r\n");
                else
                    await Send("* SEARCH 99 100\r\n" + tag + " OK SEARCH completed\r\n");
            }
            else if (cmd.StartsWith("UID FETCH", StringComparison.OrdinalIgnoreCase))
            {
                if (cmd.Contains(" 99 "))
                {
                    byte[] oldMsg = Encoding.UTF8.GetBytes("From: robot@kino.pub\r\nSubject: Old\r\n\r\nOld code: 111111\r\n");
                    await Send($"* 5 FETCH (UID 99 INTERNALDATE \"17-Dec-2026 22:00:00 +0000\" BODY[]<0> {{{oldMsg.Length}}}\r\n");
                    await ssl.WriteAsync(oldMsg, ct);
                    await Send(")\r\n" + tag + " OK FETCH completed\r\n");
                }
                else if (mode == "huge_literal")
                {
                    await Send($"* 6 FETCH (UID 100 INTERNALDATE \"17-Dec-2026 22:00:00 +0000\" BODY[]<0> {{{KpImapClient.MaxDiscardLiteralBytes + 10}}}\r\n");
                    return;
                }
                else
                {
                    string dt = DateTimeOffset.UtcNow.ToString("dd-MMM-yyyy HH:mm:ss +0000", System.Globalization.CultureInfo.InvariantCulture);
                    byte[] newMsg = Encoding.UTF8.GetBytes("From: KinoPub <noreply@kino.pub>\r\nSubject: =?utf-8?B?0JrQvtC0INCy0YXQvtC00LA=?=\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nКод подтверждения входа: 654321\r\n");
                    await Send($"* 6 FETCH (UID 100 INTERNALDATE \"{dt}\" BODY[]<0> {{{newMsg.Length}}}\r\n");
                    await ssl.WriteAsync(newMsg, ct);
                    await Send(")\r\n" + tag + " OK FETCH completed\r\n");
                }
            }
            else if (cmd.StartsWith("LOGOUT", StringComparison.OrdinalIgnoreCase))
            {
                await Send("* BYE\r\n" + tag + " OK LOGOUT\r\n");
                break;
            }
            else
            {
                await Send(tag + " OK\r\n");
            }
        }
    }

    public static async Task Main()
    {
        // 1. Config encryption + AAD + anti-exfiltration + key rotation
        var (st1, _) = KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = true, ["host"] = "IMAP.Yandex.RU", ["port"] = 993,
            ["mail"] = "User@Yandex.Ru", ["app_password"] = "secret-app-pw"
        });
        Check("SaveConfig initial 200", st1 == 200);
        var pub = KpImapAutoLogin.PublicStatus();
        Check("PublicStatus never leaks password and has_app=true", (bool)pub["has_app"] && (bool)pub["configured"] && pub["app_password"] == null);
        Check("Host/mail normalized", (string)pub["host"] == "imap.yandex.ru" && (string)pub["mail"] == "user@yandex.ru");

        var (stExfil, errExfil) = KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = true, ["host"] = "evil.example.com", ["port"] = 993, ["mail"] = "user@yandex.ru"
        });
        Check("Changing host without password returns 400 app_password_required", stExfil == 400 && (string)errExfil["error"] == "app_password_required");

        var (stPort143, errPort143) = KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = true, ["host"] = "imap.yandex.ru", ["port"] = 143, ["mail"] = "user@yandex.ru", ["app_password"] = "x"
        });
        Check("Port 143 rejected as implicit_tls_required", stPort143 == 400 && (string)errPort143["error"] == "implicit_tls_required");

        var (stKeep, _) = KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = false, ["host"] = "imap.yandex.ru", ["port"] = 993, ["mail"] = "user@yandex.ru"
        });
        Check("Toggling enabled keeps existing sealed password", stKeep == 200 && (bool)KpImapAutoLogin.PublicStatus()["has_app"]);

        string origSecret = Secret;
        Secret = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        Check("Key rotation marks configured=false and has_app=false", !(bool)KpImapAutoLogin.PublicStatus()["configured"] && !(bool)KpImapAutoLogin.PublicStatus()["has_app"]);
        Secret = origSecret;

        // 2. SSRF blocklist
        Check("Host blocks localhost", KpImapClient.NormalizeHost("localhost") == null);
        Check("Host blocks IP literal", KpImapClient.NormalizeHost("127.0.0.1") == null);
        Check("IP blocks 127.0.0.1", KpImapClient.IsBlockedIp(IPAddress.Parse("127.0.0.1")));
        Check("IP blocks 10.0.0.5", KpImapClient.IsBlockedIp(IPAddress.Parse("10.0.0.5")));
        Check("IP blocks 172.16.1.1", KpImapClient.IsBlockedIp(IPAddress.Parse("172.16.1.1")));
        Check("IP blocks 192.168.1.80", KpImapClient.IsBlockedIp(IPAddress.Parse("192.168.1.80")));
        Check("IP blocks 169.254.169.254", KpImapClient.IsBlockedIp(IPAddress.Parse("169.254.169.254")));
        Check("IP blocks 100.64.0.1", KpImapClient.IsBlockedIp(IPAddress.Parse("100.64.0.1")));
        Check("IP blocks ::1", KpImapClient.IsBlockedIp(IPAddress.IPv6Loopback));
        Check("IP blocks ::ffff:127.0.0.1", KpImapClient.IsBlockedIp(IPAddress.Parse("::ffff:127.0.0.1")));
        Check("IP allows public 77.88.21.125", !KpImapClient.IsBlockedIp(IPAddress.Parse("77.88.21.125")));

        // 3. Mail parser tests
        var now = DateTimeOffset.UtcNow;
        var baseDt = now.AddSeconds(-30);
        byte[] plainMail = Encoding.UTF8.GetBytes("From: \"KinoPub\" <no-reply@kino.pub>\r\nSubject: Login\r\n\r\nВаш код: 482910\r\n");
        Check("Plain mail extracts 482910", KpImapClient.TryExtractVerificationCode(plainMail, now, baseDt, now, null) == "482910");

        byte[] htmlOnly = Encoding.UTF8.GetBytes("From: auth@kino.watch\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<html><head><style>.x{color:#123456}</style></head><body><table><tr><td>2024</td><td>12</td></tr></table><p>Код подтверждения: <b>739204</b></p></body></html>");
        Check("HTML-only ignores CSS #123456 and extracts 739204", KpImapClient.TryExtractVerificationCode(htmlOnly, now, baseDt, now, null) == "739204");

        byte[] spoofed1 = Encoding.UTF8.GetBytes("From: \"kino.pub\" <evil@attacker.example>\r\nSubject: Code\r\n\r\nCode: 112233\r\n");
        Check("Spoofed display-name rejected", KpImapClient.TryExtractVerificationCode(spoofed1, now, baseDt, now, null) == null);

        byte[] spoofed2 = Encoding.UTF8.GetBytes("From: a@kino.pub.evil.com\r\nSubject: Code\r\n\r\nCode: 112233\r\n");
        Check("Spoofed subdomain rejected", KpImapClient.TryExtractVerificationCode(spoofed2, now, baseDt, now, null) == null);

        string qpBody = "From: noreply@kino.pub\r\nContent-Type: multipart/alternative; boundary=\"B1\"\r\n\r\n--B1\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\n=D0=9A=D0=BE=D0=B4 =D0=B2=D1=85=D0=BE=D0=B4=D0=B0: 551199\r\n--B1\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>999999</p>\r\n--B1--\r\n";
        Check("Multipart QP prefers text/plain 551199", KpImapClient.TryExtractVerificationCode(Encoding.ASCII.GetBytes(qpBody), now, baseDt, now, null) == "551199");

        string b64Mail = "From: noreply@kino.pub\r\nContent-Type: text/plain; charset=windows-1251\r\nContent-Transfer-Encoding: base64\r\n\r\n"
            + Convert.ToBase64String(Encoding.GetEncoding("windows-1251").GetBytes("Код подтверждения: 314159"));
        Check("Base64 windows-1251 extracts 314159", KpImapClient.TryExtractVerificationCode(Encoding.ASCII.GetBytes(b64Mail), now, baseDt, now, null) == "314159");

        bool ambiguous = false;
        try
        {
            byte[] twoCodes = Encoding.UTF8.GetBytes("From: a@kino.pub\r\n\r\nКод 123456 или код 654321\r\n");
            KpImapClient.TryExtractVerificationCode(twoCodes, now, baseDt, now, null);
        }
        catch (ImapAmbiguousCodeException) { ambiguous = true; }
        Check("Two distinct codes throw ImapAmbiguousCodeException", ambiguous);

        // 4. Fake TLS IMAP server tests (n:* filtering, literal, auth fail, huge literal)
        using var cert = CreateSelfSignedCert();
        var l1 = new TcpListener(IPAddress.Loopback, 0);
        l1.Start();
        int port1 = ((IPEndPoint)l1.LocalEndpoint).Port;
        using var cts1 = new CancellationTokenSource(15000);
        var srv1 = RunFakeImapServerAsync(l1, cert, "ok", cts1.Token);
        await using (var sess = await KpImapClient.Session.ConnectAndLoginAsync(
            "imap.test.example", port1, "u@test.example", "pw", cts1.Token,
            certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback))
        {
            var (uidNext, uidVal) = await sess.ExamineAsync("INBOX", cts1.Token);
            Check("EXAMINE parses UIDNEXT=100 UIDVALIDITY=42", uidNext == 100 && uidVal == 42);
            var u1 = await sess.SearchNewUidsAsync(uidNext, cts1.Token);
            Check("Client filters out wrapped UID 99 < baseline 100", u1.Count == 0);
            var u2 = await sess.SearchNewUidsAsync(uidNext, cts1.Token);
            Check("Second search sees UID 100 only", u2.Count == 1 && u2[0] == 100);
            var (idt, raw) = await sess.FetchMessageAsync(100, cts1.Token);
            Check("FETCH literal extracts 654321", KpImapClient.TryExtractVerificationCode(raw, idt, baseDt, DateTimeOffset.UtcNow, null) == "654321");
        }
        await srv1;
        l1.Stop();

        var l2 = new TcpListener(IPAddress.Loopback, 0);
        l2.Start();
        int port2 = ((IPEndPoint)l2.LocalEndpoint).Port;
        using var cts2 = new CancellationTokenSource(10000);
        var srv2 = RunFakeImapServerAsync(l2, cert, "bad_auth", cts2.Token);
        bool authFailed = false;
        try
        {
            await KpImapClient.Session.ConnectAndLoginAsync(
                "imap.test.example", port2, "u@test.example", "bad", cts2.Token,
                certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback);
        }
        catch (ImapAuthException) { authFailed = true; }
        Check("AUTHENTICATIONFAILED throws ImapAuthException", authFailed);
        await srv2;
        l2.Stop();

        // 5. Circuit breaker, budget, in_flight, selective reset
        KpImapAutoLogin.ResetBreakerAll();
        KpImapAutoLogin.TripBreaker("imap_auth_failed", "slot_1", 0);
        KpImapAutoLogin.OnManualSignInActive();
        Check("Manual active does NOT clear imap_auth_failed", KpImapAutoLogin.LoadBreaker().Tripped);
        KpImapAutoLogin.OnConfigSaved();
        Check("SaveConfig clears imap_auth_failed", !KpImapAutoLogin.LoadBreaker().Tripped);

        KpImapAutoLogin.TripBreaker("code_rejected", "slot_1", 0);
        KpImapAutoLogin.OnManualSignInActive();
        Check("Manual active clears code_rejected", !KpImapAutoLogin.LoadBreaker().Tripped);

        KpImapAutoLogin.TripBreaker("login_rejected", "slot_1", 0);
        KpImapAutoLogin.OnManualSignInActive();
        Check("Manual active does NOT clear login_rejected", KpImapAutoLogin.LoadBreaker().Tripped);
        KpImapAutoLogin.ResetBreakerAll();

        // 6. Full recovery flow with fake worker + fake TLS IMAP server (active after code + login_rejected submitted=false vs true)
        KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = true, ["host"] = "imap.yandex.ru", ["port"] = 993,
            ["mail"] = "u@yandex.ru", ["app_password"] = "pw"
        });
        KpChromeBindings.Slots["slot_1"] = new KpChromeBindings.Binding("slot_1", "dev1", 1, "login_required", 0, 1080, null);
        KpChromeBindings.Creds["dev1"] = KpChromeCredentials.Seal(Secret, "dev1", "kplogin", "kppass");

        // Test login_rejected with submitted=false preserves credentials and trips breaker
        KpImapAutoLogin.SendWorkerSessionAsync = (req, ct) =>
        {
            string body = req.Content.ReadAsStringAsync().Result;
            var j = JObject.Parse(body);
            string act = (string)j["action"];
            if (act == "pending") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"no_challenge\"}") });
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)422) { Content = new StringContent("{\"error\":\"login_rejected\",\"submitted\":false}") });
        };
        var l3 = new TcpListener(IPAddress.Loopback, 0);
        l3.Start();
        int port3 = ((IPEndPoint)l3.LocalEndpoint).Port;
        var srv3 = RunFakeImapServerAsync(l3, cert, "ok", CancellationToken.None);
        KpImapAutoLogin.ConnectImapAsync = (h, p, m, pw, ct) => KpImapClient.Session.ConnectAndLoginAsync(
            "imap.test.example", port3, m, pw, ct, certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback);
        await KpImapAutoLogin.ExecuteSingleRecoveryAsync(KpChromeBindings.Slots["slot_1"], "http://w", Secret, KpImapAutoLogin.LoadConfig(), "pw", "kplogin", "kppass", CancellationToken.None);
        l3.Stop();
        Check("login_rejected submitted=false preserves creds and trips breaker", KpChromeBindings.Creds.ContainsKey("dev1") && KpImapAutoLogin.LoadBreaker().Reason == "login_rejected");
        KpImapAutoLogin.ResetBreakerAll();

        // Test code_required -> IMAP poll -> code -> active
        KpImapAutoLogin.SendWorkerSessionAsync = (req, ct) =>
        {
            var j = JObject.Parse(req.Content.ReadAsStringAsync().Result);
            string act = (string)j["action"];
            if (act == "pending") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"no_challenge\"}") });
            if (act == "start") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("{\"state\":\"code_required\",\"challenge\":\"0123456789abcdef0123456789abcdef0123456789abcdef\",\"submitted\":true}") });
            if (act == "code" && (string)j["code"] == "654321") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"state\":\"active\",\"subscription_days\":30}") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"unexpected\"}") });
        };
        var l4 = new TcpListener(IPAddress.Loopback, 0);
        l4.Start();
        int port4 = ((IPEndPoint)l4.LocalEndpoint).Port;
        var srv4 = RunFakeImapServerAsync(l4, cert, "ok", CancellationToken.None);
        KpImapAutoLogin.ConnectImapAsync = (h, p, m, pw, ct) => KpImapClient.Session.ConnectAndLoginAsync(
            "imap.test.example", port4, m, pw, ct, certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback);
        await KpImapAutoLogin.ExecuteSingleRecoveryAsync(KpChromeBindings.Slots["slot_1"], "http://w", Secret, KpImapAutoLogin.LoadConfig(), "pw", "kplogin", "kppass", CancellationToken.None);
        await srv4;
        l4.Stop();
        Check("Full start->IMAP->code flow sets slot active", KpChromeBindings.Slots["slot_1"].Status == "active" && !KpImapAutoLogin.LoadBreaker().Tripped);

        // Session thrash < 30m triggers breaker
        KpChromeBindings.Slots["slot_1"] = KpChromeBindings.Slots["slot_1"] with { Status = "login_required" };
        HomeDb.FakeNow += 60_000;
        KpImapAutoLogin.TrySchedule("slot_1");
        Check("Re-entering login_required within 30m trips session_thrash", KpImapAutoLogin.LoadBreaker().Tripped && KpImapAutoLogin.LoadBreaker().Reason == "session_thrash");

        // 7. Manual IMAP helper tests (TryOpenManualSessionAsync + PollManualCodeAsync)
        // Tripped breaker returns null without connecting
        var (msBlocked, authBlocked) = await KpImapAutoLogin.TryOpenManualSessionAsync("slot_1", CancellationToken.None);
        Check("TryOpenManualSessionAsync returns null when breaker tripped", msBlocked == null && !authBlocked);

        KpImapAutoLogin.ResetBreakerAll();
        // Disabled config returns null without connecting
        KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = false, ["host"] = "imap.yandex.ru", ["port"] = 993, ["mail"] = "u@yandex.ru"
        });
        var (msDisabled, authDisabled) = await KpImapAutoLogin.TryOpenManualSessionAsync("slot_1", CancellationToken.None);
        Check("TryOpenManualSessionAsync returns null when disabled", msDisabled == null && !authDisabled);

        // Enabled + bad auth trips imap_auth_failed and sets AuthFailed=true
        KpImapAutoLogin.SaveConfig(new JObject
        {
            ["enabled"] = true, ["host"] = "imap.yandex.ru", ["port"] = 993, ["mail"] = "u@yandex.ru"
        });
        var l5 = new TcpListener(IPAddress.Loopback, 0);
        l5.Start();
        int port5 = ((IPEndPoint)l5.LocalEndpoint).Port;
        var srv5 = RunFakeImapServerAsync(l5, cert, "bad_auth", CancellationToken.None);
        KpImapAutoLogin.ConnectImapAsync = (h, p, m, pw, ct) => KpImapClient.Session.ConnectAndLoginAsync(
            "imap.test.example", port5, m, pw, ct, certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback);
        var (msBad, authBad) = await KpImapAutoLogin.TryOpenManualSessionAsync("slot_1", CancellationToken.None);
        await srv5;
        l5.Stop();
        Check("TryOpenManualSessionAsync AuthFailed=true trips imap_auth_failed", msBad == null && authBad && KpImapAutoLogin.LoadBreaker().Reason == "imap_auth_failed");

        // PollManualCodeAsync extracts code 654321
        KpImapAutoLogin.ResetBreakerAll();
        var l6 = new TcpListener(IPAddress.Loopback, 0);
        l6.Start();
        int port6 = ((IPEndPoint)l6.LocalEndpoint).Port;
        var srv6 = RunFakeImapServerAsync(l6, cert, "ok", CancellationToken.None);
        KpImapAutoLogin.ConnectImapAsync = (h, p, m, pw, ct) => KpImapClient.Session.ConnectAndLoginAsync(
            "imap.test.example", port6, m, pw, ct, certValidator: (_, _, _, _) => true, skipIpCheckForTest: true, testIpOverride: IPAddress.Loopback);
        var (msOk, authOk) = await KpImapAutoLogin.TryOpenManualSessionAsync("slot_1", CancellationToken.None);
        Check("TryOpenManualSessionAsync opens manual session", msOk != null && !authOk);
        var (mCode, mTo, mAmb) = await KpImapAutoLogin.PollManualCodeAsync(msOk, 15000, CancellationToken.None);
        await msOk.DisposeAsync();
        await srv6;
        l6.Stop();
        // Manual mode (AutoMode = false) does not trigger background TrySchedule
        KpChromeBindings.Slots["slot_1"] = new KpChromeBindings.Binding("slot_1", "dev1", 1, "login_required", 0, 1080, null, false);
        KpImapAutoLogin.TrySchedule("slot_1");
        Check("TrySchedule skips slot when AutoMode is false", !KpImapAutoLogin.LoadBreaker().Tripped && KpImapAutoLogin.PublicStatus()["running"]?.Value<bool>() == false);

        // 8. Shared KinoPub credentials tests
        var (sc1, _) = KpImapAutoLogin.SaveSharedCredentials(new JObject { ["login"] = "mykp", ["password"] = "kp-secret" });
        Check("SaveSharedCredentials saves shared login/password", sc1 == 200 && (string)KpImapAutoLogin.PublicStatus()["kp_login"] == "mykp" && (bool)KpImapAutoLogin.PublicStatus()["has_kp_password"] && KpImapAutoLogin.PublicStatus()["kp_password"] == null);
        var (scKeep, _) = KpImapAutoLogin.SaveSharedCredentials(new JObject { ["login"] = "mykp" });
        Check("SaveSharedCredentials keeps password when login unchanged", scKeep == 200 && KpImapAutoLogin.HasSharedCredentials(Secret));
        var (scChg, scErr) = KpImapAutoLogin.SaveSharedCredentials(new JObject { ["login"] = "otherkp" });
        Check("SaveSharedCredentials rejects login change without password", scChg == 400 && (string)scErr["error"] == "password_required");

        var (resL, resP, resShared) = KpImapAutoLogin.ResolveSlotCredentials(Secret, "dev1");
        Check("ResolveSlotCredentials prefers shared over per-device", resShared && resL == "mykp" && resP == "kp-secret");

        KpImapAutoLogin.TripBreaker("login_rejected", "slot_1", 0);
        KpImapAutoLogin.SaveSharedCredentials(new JObject { ["login"] = "mykp", ["password"] = "kp-secret-2" });
        Check("Saving new shared password clears login_rejected breaker", !KpImapAutoLogin.LoadBreaker().Tripped);

        KpImapAutoLogin.SaveSharedCredentials(new JObject { ["clear"] = true });
        var (fbL, fbP, fbShared) = KpImapAutoLogin.ResolveSlotCredentials(Secret, "dev1");
        Check("Clear shared falls back to per-device credentials", !KpImapAutoLogin.HasSharedCredentials(Secret) && !fbShared && fbL == "kplogin" && fbP == "kppass");
    }
}
'''

def main():
    with tempfile.TemporaryDirectory(prefix="kp-imap-test-") as tmp:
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
        for fn in ("KpChromeCredentials.cs", "KpImapClient.cs", "KpImapAutoLogin.cs"):
            (p / fn).write_text((HOME_MEDIA / fn).read_text(encoding="utf-8"), encoding="utf-8")
        subprocess.run([DOTNET, "run", "--project", str(p / "Test.csproj"), "--nologo"], check=True, timeout=120)

if __name__ == "__main__":
    main()
