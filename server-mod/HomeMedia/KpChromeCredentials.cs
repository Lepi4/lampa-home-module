using System;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeMedia;

static class KpChromeCredentials
{
    static AesGcm Cipher(string secret)
        => new AesGcm(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes("HomeMedia/KinoPub/device-credentials/v1")), 16);

    internal static string Seal(string secret, string device, string login, string password)
    {
        byte[] plain = Encoding.UTF8.GetBytes(new JObject { ["login"] = login, ["password"] = password }.ToString(Formatting.None));
        try
        {
            byte[] box = new byte[28 + plain.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0, 12));
            using var cipher = Cipher(secret);
            cipher.Encrypt(box.AsSpan(0, 12), plain, box.AsSpan(28), box.AsSpan(12, 16), Encoding.UTF8.GetBytes(device));
            return Convert.ToBase64String(box);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static JObject Open(string secret, string device, string value)
    {
        if (secret == null || secret.Length < 32 || string.IsNullOrEmpty(value)) return null;
        byte[] plain = null;
        try
        {
            byte[] box = Convert.FromBase64String(value);
            if (box.Length <= 28) return null;
            plain = new byte[box.Length - 28];
            using var cipher = Cipher(secret);
            cipher.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), plain, Encoding.UTF8.GetBytes(device));
            return JObject.Parse(Encoding.UTF8.GetString(plain));
        }
        catch (Exception e) when (e is FormatException or CryptographicException or JsonException) { return null; }
        finally { if (plain != null) CryptographicOperations.ZeroMemory(plain); }
    }
}
