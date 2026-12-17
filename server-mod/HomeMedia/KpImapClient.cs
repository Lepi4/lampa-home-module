using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HomeMedia;

sealed class ImapAuthException : Exception
{
    public ImapAuthException(string message) : base(message) { }
}

sealed class ImapTransientException : Exception
{
    public ImapTransientException(string message) : base(message) { }
}

sealed class ImapAmbiguousCodeException : Exception
{
    public ImapAmbiguousCodeException(string message) : base(message) { }
}

static class KpImapClient
{
    internal const int MaxLineBytes = 8 * 1024;
    internal const int MaxLiteralBytes = 256 * 1024;
    internal const int MaxDiscardLiteralBytes = 16 * 1024 * 1024;
    internal const int ConnectTimeoutMs = 10_000;
    internal const int IoTimeoutMs = 15_000;

    static readonly string[] DefaultAllowedSenderDomains = { "kino.pub", "kino.watch" };
    static readonly int[] ForbiddenPorts = { 25, 143, 587 };

    static KpImapClient()
    {
        try
        {
            if (Type.GetType("System.Text.CodePagesEncodingProvider, System.Text.Encoding.CodePages")
                ?.GetProperty("Instance")?.GetValue(null) is EncodingProvider ep)
                Encoding.RegisterProvider(ep);
        }
        catch { }
    }

    internal static string NormalizeHost(string raw)
    {
        string trimmed = (raw ?? "").Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 253) return null;
        foreach (char c in trimmed)
            if (c <= 0x20 || c == 0x7f || c == '/' || c == '\\' || c == '@' || c == ':') return null;
        if (IPAddress.TryParse(trimmed, out _)) return null;
        string ascii;
        try { ascii = new IdnMapping().GetAscii(trimmed).ToLowerInvariant(); }
        catch { return null; }
        if (string.IsNullOrEmpty(ascii) || ascii.Length > 253 || IPAddress.TryParse(ascii, out _)) return null;
        if (ascii == "localhost" || ascii.EndsWith(".localhost", StringComparison.Ordinal)
            || ascii.EndsWith(".local", StringComparison.Ordinal) || ascii.EndsWith(".internal", StringComparison.Ordinal))
            return null;
        string[] labels = ascii.Split('.');
        if (labels.Length < 2) return null;
        foreach (string label in labels)
        {
            if (label.Length is < 1 or > 63) return null;
            if (!IsAsciiLetterOrDigit(label[0]) || !IsAsciiLetterOrDigit(label[^1])) return null;
            foreach (char ch in label)
                if (!IsAsciiLetterOrDigit(ch) && ch != '-') return null;
        }
        return ascii;
    }

    static bool IsAsciiLetterOrDigit(char c)
        => (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');

    internal static bool IsAllowedTlsPort(int port)
        => port is >= 1 and <= 65535 && !ForbiddenPorts.Contains(port);

    internal static string NormalizeMail(string raw)
    {
        string s = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(s) || s.Length > 254 || s.IndexOfAny(new[] { '\r', '\n', '\0', ' ' }) >= 0) return null;
        int at = s.LastIndexOf('@');
        if (at <= 0 || at == s.Length - 1) return null;
        return s.ToLowerInvariant();
    }

    internal static bool IsBlockedIp(IPAddress ip)
    {
        if (ip == null) return true;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            byte[] b = ip.GetAddressBytes();
            if (b[0] == 0) return true;                                  // 0.0.0.0/8
            if (b[0] == 10) return true;                                 // 10.0.0.0/8
            if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true;   // 100.64.0.0/10
            if (b[0] == 127) return true;                                // 127.0.0.0/8
            if (b[0] == 169 && b[1] == 254) return true;                 // 169.254.0.0/16
            if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;    // 172.16.0.0/12
            if (b[0] == 192 && b[1] == 168) return true;                 // 192.168.0.0/16
            if (b[0] >= 224) return true;                                // 224.0.0.0/4 multicast + 240/4 reserved
            return false;
        }
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6None) || ip.Equals(IPAddress.IPv6Any)) return true;
            byte[] b = ip.GetAddressBytes();
            if ((b[0] & 0xfe) == 0xfc) return true;                      // fc00::/7 ULA
            if (b[0] == 0xfe && (b[1] & 0xc0) == 0x80) return true;      // fe80::/10 link-local
            if (b[0] == 0xff) return true;                               // ff00::/8 multicast
            return false;
        }
        return true;
    }

    internal static async Task<IPAddress> ResolveValidatedIpAsync(string normalizedHost, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(normalizedHost))
            throw new ImapTransientException("imap_host_invalid");
        IPAddress[] addrs;
        try
        {
            using var dnsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dnsCts.CancelAfter(ConnectTimeoutMs);
            addrs = await Dns.GetHostAddressesAsync(normalizedHost, dnsCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { throw new ImapTransientException("imap_dns_error"); }
        if (addrs == null || addrs.Length == 0)
            throw new ImapTransientException("imap_dns_empty");
        foreach (IPAddress ip in addrs)
        {
            if (IsBlockedIp(ip))
                throw new ImapTransientException("imap_ssrf_blocked");
        }
        return addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addrs[0];
    }

    internal sealed class Session : IAsyncDisposable
    {
        readonly TcpClient tcp;
        readonly SslStream ssl;
        readonly ImapLineReader reader;
        int tagSeq;

        Session(TcpClient tcp, SslStream ssl)
        {
            this.tcp = tcp;
            this.ssl = ssl;
            reader = new ImapLineReader(ssl);
        }

        public static async Task<Session> ConnectAndLoginAsync(
            string host, int port, string mail, string password,
            CancellationToken ct,
            RemoteCertificateValidationCallback certValidator = null,
            bool skipIpCheckForTest = false,
            IPAddress testIpOverride = null)
        {
            string normHost = NormalizeHost(host);
            if (!skipIpCheckForTest && normHost == null)
                throw new ImapTransientException("imap_host_invalid");
            if (!IsAllowedTlsPort(port))
                throw new ImapTransientException("implicit_tls_required");
            if (string.IsNullOrEmpty(mail) || mail.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0
                || string.IsNullOrEmpty(password) || password.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0)
                throw new ImapAuthException("imap_auth_invalid_chars");

            IPAddress targetIp = testIpOverride ?? await ResolveValidatedIpAsync(normHost ?? host, ct).ConfigureAwait(false);
            var tcp = new TcpClient(targetIp.AddressFamily);
            SslStream ssl = null;
            try
            {
                using (var connCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connCts.CancelAfter(ConnectTimeoutMs);
                    await tcp.ConnectAsync(targetIp, port, connCts.Token).ConfigureAwait(false);
                }
                ssl = certValidator != null
                    ? new SslStream(tcp.GetStream(), false, certValidator)
                    : new SslStream(tcp.GetStream(), false);
                using (var tlsCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    tlsCts.CancelAfter(ConnectTimeoutMs);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = normHost ?? host,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                    }, tlsCts.Token).ConfigureAwait(false);
                }
                var sess = new Session(tcp, ssl);
                await sess.ReadGreetingAndAuthAsync(mail, password, ct).ConfigureAwait(false);
                return sess;
            }
            catch
            {
                try { ssl?.Dispose(); } catch { }
                try { tcp.Dispose(); } catch { }
                throw;
            }
        }

        async Task ReadGreetingAndAuthAsync(string mail, string password, CancellationToken ct)
        {
            ImapLine greeting = await reader.ReadLineAsync(IoTimeoutMs, ct).ConfigureAwait(false);
            if (!greeting.Text.StartsWith("* OK", StringComparison.OrdinalIgnoreCase)
                && !greeting.Text.StartsWith("* PREAUTH", StringComparison.OrdinalIgnoreCase))
                throw new ImapTransientException("imap_bad_greeting");

            var capResp = await CommandAsync("CAPABILITY", ct).ConfigureAwait(false);
            if (!capResp.IsOk)
                throw new ImapTransientException("imap_capability_failed");
            string caps = string.Join(" ", capResp.Untagged.Select(u => u.Text)).ToUpperInvariant();
            if (greeting.Text.StartsWith("* PREAUTH", StringComparison.OrdinalIgnoreCase))
                return;

            if (caps.Contains("AUTH=PLAIN"))
            {
                string sasl = Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{mail}\0{password}"));
                ImapResponse authResp;
                if (caps.Contains("SASL-IR"))
                {
                    authResp = await CommandAsync($"AUTHENTICATE PLAIN {sasl}", ct).ConfigureAwait(false);
                }
                else
                {
                    string tag = NextTag();
                    await WriteLineAsync($"{tag} AUTHENTICATE PLAIN", ct).ConfigureAwait(false);
                    await ExpectContinuationAsync(ct).ConfigureAwait(false);
                    await WriteLineAsync(sasl, ct).ConfigureAwait(false);
                    authResp = await ReadTaggedResponseAsync(tag, ct).ConfigureAwait(false);
                }
                if (!authResp.IsOk)
                {
                    if (authResp.IsNo) throw new ImapAuthException("imap_auth_failed");
                    throw new ImapTransientException("imap_auth_error");
                }
                return;
            }
            if (caps.Contains("LOGINDISABLED"))
                throw new ImapAuthException("imap_login_disabled");

            ImapResponse loginResp;
            if (IsQuotedSafe(mail) && IsQuotedSafe(password))
            {
                loginResp = await CommandAsync($"LOGIN \"{EscapeQuoted(mail)}\" \"{EscapeQuoted(password)}\"", ct).ConfigureAwait(false);
            }
            else
            {
                byte[] mailBytes = Encoding.UTF8.GetBytes(mail);
                byte[] passBytes = Encoding.UTF8.GetBytes(password);
                string tag = NextTag();
                await WriteLineAsync($"{tag} LOGIN {{{mailBytes.Length}}}", ct).ConfigureAwait(false);
                await ExpectContinuationAsync(ct).ConfigureAwait(false);
                await WriteBytesAndCrLfAsync(mailBytes, ct).ConfigureAwait(false);
                await WriteBytesAsync(Encoding.ASCII.GetBytes($" {{{passBytes.Length}}}\r\n"), ct).ConfigureAwait(false);
                await ExpectContinuationAsync(ct).ConfigureAwait(false);
                await WriteBytesAndCrLfAsync(passBytes, ct).ConfigureAwait(false);
                loginResp = await ReadTaggedResponseAsync(tag, ct).ConfigureAwait(false);
            }
            if (!loginResp.IsOk)
            {
                if (loginResp.IsNo) throw new ImapAuthException("imap_auth_failed");
                throw new ImapTransientException("imap_auth_error");
            }
        }

        static bool IsQuotedSafe(string s)
        {
            foreach (char c in s)
                if (c < 0x20 || c > 0x7e) return false;
            return true;
        }

        static string EscapeQuoted(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");

        string NextTag() => $"A{++tagSeq:D4}";

        async Task WriteLineAsync(string line, CancellationToken ct)
            => await WriteBytesAsync(Encoding.ASCII.GetBytes(line + "\r\n"), ct).ConfigureAwait(false);

        async Task WriteBytesAndCrLfAsync(byte[] data, CancellationToken ct)
        {
            await WriteBytesAsync(data, ct).ConfigureAwait(false);
            await WriteBytesAsync(new byte[] { (byte)'\r', (byte)'\n' }, ct).ConfigureAwait(false);
        }

        async Task WriteBytesAsync(byte[] data, CancellationToken ct)
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(IoTimeoutMs);
            await ssl.WriteAsync(data, ioCts.Token).ConfigureAwait(false);
            await ssl.FlushAsync(ioCts.Token).ConfigureAwait(false);
        }

        async Task ExpectContinuationAsync(CancellationToken ct)
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(IoTimeoutMs, ct).ConfigureAwait(false);
                if (line.Text.StartsWith("+", StringComparison.Ordinal)) return;
                if (!line.Text.StartsWith("*", StringComparison.Ordinal))
                    throw new ImapTransientException("imap_unexpected_continuation");
            }
        }

        public async Task<ImapResponse> CommandAsync(string cmd, CancellationToken ct)
        {
            string tag = NextTag();
            await WriteLineAsync($"{tag} {cmd}", ct).ConfigureAwait(false);
            return await ReadTaggedResponseAsync(tag, ct).ConfigureAwait(false);
        }

        async Task<ImapResponse> ReadTaggedResponseAsync(string tag, CancellationToken ct)
        {
            var untagged = new List<ImapLine>();
            while (true)
            {
                var line = await reader.ReadLineAsync(IoTimeoutMs, ct).ConfigureAwait(false);
                if (line.Text.StartsWith(tag + " ", StringComparison.Ordinal))
                    return new ImapResponse(line.Text.Substring(tag.Length + 1), untagged);
                untagged.Add(line);
            }
        }

        public async Task<(long UidNext, long UidValidity)> ExamineAsync(string mailbox, CancellationToken ct)
        {
            var resp = await CommandAsync($"EXAMINE \"{EscapeQuoted(mailbox)}\"", ct).ConfigureAwait(false);
            if (!resp.IsOk) throw new ImapTransientException("imap_examine_failed");
            long uidNext = 0;
            long uidValidity = 0;
            foreach (var u in resp.Untagged)
            {
                var mn = Regex.Match(u.Text, @"\[UIDNEXT\s+(\d+)\]", RegexOptions.IgnoreCase);
                if (mn.Success && long.TryParse(mn.Groups[1].Value, out long n)) uidNext = n;
                var mv = Regex.Match(u.Text, @"\[UIDVALIDITY\s+(\d+)\]", RegexOptions.IgnoreCase);
                if (mv.Success && long.TryParse(mv.Groups[1].Value, out long v)) uidValidity = v;
            }
            if (uidNext <= 0)
            {
                var all = await SearchAllUidsAsync(ct).ConfigureAwait(false);
                uidNext = all.Count > 0 ? all.Max() + 1 : 1;
            }
            return (uidNext, uidValidity);
        }

        public async Task<string> FindJunkMailboxAsync(CancellationToken ct)
        {
            var resp = await CommandAsync("LIST \"\" \"*\"", ct).ConfigureAwait(false);
            if (!resp.IsOk) return null;
            foreach (var u in resp.Untagged)
            {
                if (!u.Text.StartsWith("* LIST ", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Regex.Match(u.Text, @"^\*\s+LIST\s+\(([^)]*)\)\s+(?:""[^""]*""|NIL)\s+(.+)$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                if (!m.Groups[1].Value.Contains(@"\Junk", StringComparison.OrdinalIgnoreCase)) continue;
                string name = m.Groups[2].Value.Trim();
                if (u.Literal != null && u.Literal.Length > 0 && Regex.IsMatch(name, @"^\{\d+\+?\}$"))
                {
                    name = Encoding.ASCII.GetString(u.Literal);
                    if (name.IndexOfAny(new[] { '\r', '\n', '\0' }) >= 0) continue;
                }
                else if (name.StartsWith("\"") && name.EndsWith("\"") && name.Length >= 2)
                {
                    name = name.Substring(1, name.Length - 2).Replace("\\\"", "\"").Replace("\\\\", "\\");
                }
                if (!string.IsNullOrEmpty(name)) return name;
            }
            return null;
        }

        async Task<List<long>> SearchAllUidsAsync(CancellationToken ct)
        {
            var resp = await CommandAsync("UID SEARCH ALL", ct).ConfigureAwait(false);
            return ParseSearchUids(resp);
        }

        public async Task<List<long>> SearchNewUidsAsync(long baselineUid, CancellationToken ct)
        {
            var noop = await CommandAsync("NOOP", ct).ConfigureAwait(false);
            if (!noop.IsOk) throw new ImapTransientException("imap_noop_failed");
            var resp = await CommandAsync($"UID SEARCH UID {baselineUid}:*", ct).ConfigureAwait(false);
            if (!resp.IsOk) throw new ImapTransientException("imap_search_failed");
            return ParseSearchUids(resp).Where(u => u >= baselineUid).Distinct().OrderByDescending(u => u).Take(10).ToList();
        }

        static List<long> ParseSearchUids(ImapResponse resp)
        {
            var list = new List<long>();
            foreach (var u in resp.Untagged)
            {
                if (!u.Text.StartsWith("* SEARCH", StringComparison.OrdinalIgnoreCase)) continue;
                string rest = u.Text.Length > 8 ? u.Text.Substring(8) : "";
                foreach (string tok in rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    if (long.TryParse(tok, out long uid) && uid > 0) list.Add(uid);
            }
            return list;
        }

        public async Task<(DateTimeOffset? InternalDate, byte[] RawMessage)> FetchMessageAsync(long uid, CancellationToken ct)
        {
            var resp = await CommandAsync($"UID FETCH {uid} (INTERNALDATE BODY.PEEK[]<0.{MaxLiteralBytes}>)", ct).ConfigureAwait(false);
            if (!resp.IsOk) return (null, null);
            DateTimeOffset? internalDate = null;
            byte[] raw = null;
            foreach (var u in resp.Untagged)
            {
                if (!u.Text.StartsWith("* ", StringComparison.Ordinal) || !u.Text.Contains("FETCH", StringComparison.OrdinalIgnoreCase)) continue;
                var dm = Regex.Match(u.Text, @"INTERNALDATE\s+""([^""]+)""", RegexOptions.IgnoreCase);
                if (dm.Success && TryParseInternalDate(dm.Groups[1].Value, out var dt))
                    internalDate = dt;
                if (u.Literal != null && u.Literal.Length > 0)
                    raw = u.Literal;
            }
            return (internalDate, raw);
        }

        public async ValueTask DisposeAsync()
        {
            try { await CommandAsync("LOGOUT", new CancellationTokenSource(2000).Token).ConfigureAwait(false); } catch { }
            try { ssl.Dispose(); } catch { }
            try { tcp.Dispose(); } catch { }
        }
    }

    internal sealed record ImapLine(string Text, byte[] Literal);

    internal sealed record ImapResponse(string StatusLine, List<ImapLine> Untagged)
    {
        public bool IsOk => StatusLine.StartsWith("OK ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(StatusLine, "OK", StringComparison.OrdinalIgnoreCase);
        public bool IsNo => StatusLine.StartsWith("NO ", StringComparison.OrdinalIgnoreCase)
            || string.Equals(StatusLine, "NO", StringComparison.OrdinalIgnoreCase);
    }

    internal sealed class ImapLineReader
    {
        readonly Stream stream;
        readonly byte[] buf = new byte[8192];
        int pos, len;

        public ImapLineReader(Stream stream) { this.stream = stream; }

        async Task<int> ReadByteAsync(CancellationToken ct)
        {
            if (pos >= len)
            {
                pos = 0;
                len = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                if (len == 0) throw new ImapTransientException("imap_eof");
            }
            return buf[pos++];
        }

        async Task<byte[]> ReadExactAsync(int count, CancellationToken ct)
        {
            if (count > MaxLiteralBytes)
            {
                if (count > MaxDiscardLiteralBytes) throw new ImapTransientException("imap_literal_too_large");
                int rem = count;
                byte[] scratch = new byte[8192];
                while (rem > 0)
                {
                    int avail = len - pos;
                    if (avail > 0)
                    {
                        int take = Math.Min(avail, rem);
                        pos += take;
                        rem -= take;
                        continue;
                    }
                    int read = await stream.ReadAsync(scratch, 0, Math.Min(scratch.Length, rem), ct).ConfigureAwait(false);
                    if (read == 0) throw new ImapTransientException("imap_eof");
                    rem -= read;
                }
                return Array.Empty<byte>();
            }
            byte[] dst = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int avail = len - pos;
                if (avail > 0)
                {
                    int take = Math.Min(avail, count - offset);
                    Buffer.BlockCopy(buf, pos, dst, offset, take);
                    pos += take;
                    offset += take;
                    continue;
                }
                int read = await stream.ReadAsync(dst, offset, count - offset, ct).ConfigureAwait(false);
                if (read == 0) throw new ImapTransientException("imap_eof");
                offset += read;
            }
            return dst;
        }

        async Task<string> ReadRawLineAsync(CancellationToken ct)
        {
            using var ms = new MemoryStream(128);
            while (true)
            {
                int b = await ReadByteAsync(ct).ConfigureAwait(false);
                if (b == '\n')
                {
                    byte[] arr = ms.ToArray();
                    int end = arr.Length;
                    if (end > 0 && arr[end - 1] == '\r') end--;
                    return Encoding.ASCII.GetString(arr, 0, end);
                }
                if (ms.Length >= MaxLineBytes) throw new ImapTransientException("imap_line_too_long");
                ms.WriteByte((byte)b);
            }
        }

        public async Task<ImapLine> ReadLineAsync(int timeoutMs, CancellationToken ct)
        {
            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(timeoutMs);
            string line = await ReadRawLineAsync(ioCts.Token).ConfigureAwait(false);
            byte[] literal = null;
            var lm = Regex.Match(line, @"\{(\d+)\+?\}$");
            if (lm.Success && int.TryParse(lm.Groups[1].Value, out int litLen) && litLen >= 0)
            {
                literal = await ReadExactAsync(litLen, ioCts.Token).ConfigureAwait(false);
                // After a literal, the IMAP response line continues up to CRLF (usually ")" on FETCH).
                string tail = await ReadRawLineAsync(ioCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(tail)) line += tail;
            }
            return new ImapLine(line, literal);
        }
    }

    internal static bool TryParseInternalDate(string raw, out DateTimeOffset dto)
        => DateTimeOffset.TryParseExact((raw ?? "").Trim(),
            new[] { "d-MMM-yyyy HH:mm:ss zzz", "dd-MMM-yyyy HH:mm:ss zzz" },
            CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out dto);

    internal static string[] NormalizeAllowedDomains(IEnumerable<string> domains)
    {
        var list = new List<string>();
        if (domains != null)
        {
            foreach (string d in domains)
            {
                string norm = (d ?? "").Trim().TrimStart('.').ToLowerInvariant();
                if (!string.IsNullOrEmpty(norm) && norm.Contains('.') && !norm.Any(char.IsWhiteSpace))
                    list.Add(norm);
            }
        }
        return list.Count > 0 ? list.Distinct().ToArray() : DefaultAllowedSenderDomains;
    }

    internal static bool IsSenderAllowed(string fromHeader, string[] allowedDomains)
    {
        if (string.IsNullOrWhiteSpace(fromHeader)) return false;
        string decoded = DecodeRfc2047(fromHeader);
        var domains = NormalizeAllowedDomains(allowedDomains);
        string addr = ExtractAddrSpec(decoded);
        if (string.IsNullOrEmpty(addr)) return false;
        int at = addr.LastIndexOf('@');
        if (at <= 0 || at == addr.Length - 1) return false;
        string domain = addr.Substring(at + 1).Trim().TrimEnd('.').ToLowerInvariant();
        foreach (string allowed in domains)
        {
            if (domain == allowed || domain.EndsWith("." + allowed, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static string ExtractAddrSpec(string decodedFrom)
    {
        var angle = Regex.Matches(decodedFrom, @"<([^<>\s@]+@[^<>\s@]+)>");
        if (angle.Count > 0) return angle[0].Groups[1].Value;
        // Strip quoted display-name tokens so "kino.pub" <evil@bad.tld> cannot fool fallback matching.
        string noQuotes = Regex.Replace(decodedFrom, @"""(?:\\.|[^""\\])*""", " ");
        var plain = Regex.Match(noQuotes, @"\b([A-Za-z0-9.!#$%&'*+/=?^_`{|}~-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,})\b");
        return plain.Success ? plain.Groups[1].Value : null;
    }

    internal static string DecodeRfc2047(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        // Remove whitespace between adjacent encoded words per RFC 2047 section 6.2.
        string collapsed = Regex.Replace(input, @"\?=\s+=\?", "?==?");
        return Regex.Replace(collapsed, @"=\?([^?]+)\?([BbQq])\?([^?]*)\?=", m =>
        {
            string charset = m.Groups[1].Value;
            string enc = m.Groups[2].Value.ToUpperInvariant();
            string payload = m.Groups[3].Value;
            try
            {
                Encoding e = ResolveEncoding(charset);
                if (enc == "B")
                {
                    int mod = payload.Length % 4;
                    if (mod != 0) payload = payload.Substring(0, payload.Length - mod);
                    return e.GetString(Convert.FromBase64String(payload));
                }
                return e.GetString(DecodeQuotedPrintableBytes(payload.Replace('_', ' ')));
            }
            catch { return m.Value; }
        });
    }

    static Encoding ResolveEncoding(string charset)
    {
        string cs = (charset ?? "").Trim().Trim('"');
        if (string.IsNullOrEmpty(cs)) return Encoding.UTF8;
        try { return Encoding.GetEncoding(cs); }
        catch { return Encoding.UTF8; }
    }

    internal static byte[] DecodeQuotedPrintableBytes(string text)
    {
        using var ms = new MemoryStream(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '=')
            {
                if (i + 1 < text.Length && text[i + 1] == '\r')
                {
                    i += (i + 2 < text.Length && text[i + 2] == '\n') ? 2 : 1;
                    continue;
                }
                if (i + 1 < text.Length && text[i + 1] == '\n') { i++; continue; }
                if (i + 2 < text.Length && TryHex(text[i + 1], out int hi) && TryHex(text[i + 2], out int lo))
                {
                    ms.WriteByte((byte)((hi << 4) | lo));
                    i += 2;
                    continue;
                }
            }
            ms.WriteByte((byte)(c & 0xff));
        }
        return ms.ToArray();
    }

    static bool TryHex(char c, out int val)
    {
        if (c >= '0' && c <= '9') { val = c - '0'; return true; }
        if (c >= 'a' && c <= 'f') { val = 10 + c - 'a'; return true; }
        if (c >= 'A' && c <= 'F') { val = 10 + c - 'A'; return true; }
        val = 0;
        return false;
    }

    internal static string TryExtractVerificationCode(
        byte[] rawMessage, DateTimeOffset? internalDate,
        DateTimeOffset baselineUtc, DateTimeOffset nowUtc,
        string[] allowedDomains)
    {
        if (rawMessage == null || rawMessage.Length == 0) return null;
        if (internalDate.HasValue)
        {
            if (internalDate.Value < baselineUtc.AddMinutes(-2) || internalDate.Value > nowUtc.AddMinutes(5))
                return null;
        }
        var (headers, bodyBytes) = SplitHeadersAndBody(rawMessage);
        string from = headers.TryGetValue("from", out var f) ? f : "";
        if (!IsSenderAllowed(from, allowedDomains)) return null;

        string subject = DecodeRfc2047(headers.TryGetValue("subject", out var subj) ? subj : "");
        var (plainText, htmlText) = ExtractBodies(headers, bodyBytes);
        string text = !string.IsNullOrWhiteSpace(plainText) ? plainText : HtmlToText(htmlText);
        if (string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(subject)) return null;

        return FindVerificationCodeInText(subject, text);
    }

    static (Dictionary<string, string> Headers, byte[] Body) SplitHeadersAndBody(byte[] raw)
    {
        int split = -1, bodyStart = raw.Length;
        for (int i = 0; i < raw.Length - 1; i++)
        {
            if (raw[i] == '\r' && i + 3 < raw.Length && raw[i + 1] == '\n' && raw[i + 2] == '\r' && raw[i + 3] == '\n')
            { split = i; bodyStart = i + 4; break; }
            if (raw[i] == '\n' && raw[i + 1] == '\n')
            { split = i; bodyStart = i + 2; break; }
        }
        string hdrRaw = split >= 0 ? Encoding.ASCII.GetString(raw, 0, split) : Encoding.ASCII.GetString(raw);
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string curKey = null;
        foreach (string line in hdrRaw.Replace("\r\n", "\n").Split('\n'))
        {
            if ((line.StartsWith(" ") || line.StartsWith("\t")) && curKey != null)
            {
                dict[curKey] += " " + line.Trim();
                continue;
            }
            int idx = line.IndexOf(':');
            if (idx <= 0) continue;
            curKey = line.Substring(0, idx).Trim().ToLowerInvariant();
            string val = line.Substring(idx + 1).Trim();
            if (!dict.ContainsKey(curKey)) dict[curKey] = val;
        }
        byte[] body = bodyStart < raw.Length ? raw[bodyStart..] : Array.Empty<byte>();
        return (dict, body);
    }

    static (string Plain, string Html) ExtractBodies(Dictionary<string, string> headers, byte[] bodyBytes)
    {
        string ctype = headers.TryGetValue("content-type", out var ct) ? ct : "text/plain; charset=utf-8";
        if (ctype.Contains("multipart/", StringComparison.OrdinalIgnoreCase))
        {
            var bm = Regex.Match(ctype, @"boundary\s*=\s*(?:""([^""]+)""|([^\s;]+))", RegexOptions.IgnoreCase);
            if (bm.Success)
            {
                string boundary = bm.Groups[1].Success ? bm.Groups[1].Value : bm.Groups[2].Value;
                string bodyAscii = Encoding.Latin1.GetString(bodyBytes);
                string marker = "--" + boundary;
                string plain = null, html = null;
                foreach (string part in bodyAscii.Split(new[] { marker }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.StartsWith("--", StringComparison.Ordinal)) break;
                    string trimmed = part.TrimStart('\r', '\n');
                    if (string.IsNullOrWhiteSpace(trimmed)) continue;
                    var (ph, pb) = SplitHeadersAndBody(Encoding.Latin1.GetBytes(trimmed));
                    var (p, h) = ExtractBodies(ph, pb);
                    if (!string.IsNullOrWhiteSpace(p) && plain == null) plain = p;
                    if (!string.IsNullOrWhiteSpace(h) && html == null) html = h;
                }
                return (plain, html);
            }
        }

        string cte = (headers.TryGetValue("content-transfer-encoding", out var cteVal) ? cteVal : "").Trim().ToLowerInvariant();
        string charset = "utf-8";
        var cm = Regex.Match(ctype, @"charset\s*=\s*(?:""([^""]+)""|([^\s;]+))", RegexOptions.IgnoreCase);
        if (cm.Success) charset = cm.Groups[1].Success ? cm.Groups[1].Value : cm.Groups[2].Value;

        byte[] decoded = bodyBytes;
        if (cte == "base64")
        {
            try
            {
                string b64 = Regex.Replace(Encoding.ASCII.GetString(bodyBytes), @"\s+", "");
                int mod = b64.Length % 4;
                if (mod != 0) b64 = b64.Substring(0, b64.Length - mod);
                decoded = Convert.FromBase64String(b64);
            }
            catch { decoded = bodyBytes; }
        }
        else if (cte == "quoted-printable")
        {
            decoded = DecodeQuotedPrintableBytes(Encoding.Latin1.GetString(bodyBytes));
        }

        string str = ResolveEncoding(charset).GetString(decoded);
        if (ctype.Contains("text/html", StringComparison.OrdinalIgnoreCase)) return (null, str);
        return (str, null);
    }

    internal static string HtmlToText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        string s = Regex.Replace(html, @"<(head|style|script)\b[^>]*>[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<\s*(?:br|/?(?:p|div|tr|td|th|li|h[1-6]))\b[^>]*>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<[^>]+>", "");
        return WebUtility.HtmlDecode(s);
    }

    static readonly Regex KeywordRegex = new(
        @"код|вход|подтвержд|авторизац|верификац|парол|code|login|verif|confirm|kino\.pub|kino\.watch",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static string FindVerificationCodeInText(string subject, string bodyText)
    {
        string combined = ((subject ?? "") + "\n" + (bodyText ?? "")).Replace("\r\n", "\n");
        string cleaned = Regex.Replace(combined, @"https?://\S+", " ");
        cleaned = Regex.Replace(cleaned, @"#\d{6}\b|&#\d{6};", " ");
        bool hasGlobalKeyword = KeywordRegex.IsMatch(cleaned);

        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(cleaned, @"(?<![\d:./-])\d{6}(?![\d:./-])"))
        {
            int start = Math.Max(0, m.Index - 80);
            int end = Math.Min(cleaned.Length, m.Index + m.Length + 80);
            string window = cleaned.Substring(start, end - start);
            bool nearKeyword = KeywordRegex.IsMatch(window);

            int lineStart = cleaned.LastIndexOf('\n', m.Index);
            lineStart = lineStart < 0 ? 0 : lineStart + 1;
            int lineEnd = cleaned.IndexOf('\n', m.Index);
            lineEnd = lineEnd < 0 ? cleaned.Length : lineEnd;
            string line = cleaned.Substring(lineStart, lineEnd - lineStart).Trim();
            bool standaloneLine = line == m.Value;

            if (nearKeyword || (hasGlobalKeyword && standaloneLine))
                candidates.Add(m.Value);
        }
        if (candidates.Count == 0) return null;
        if (candidates.Count > 1) throw new ImapAmbiguousCodeException("code_ambiguous");
        return candidates.First();
    }
}
