using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using AuraCloud.Models;

namespace AuraCloud.Services;

/// <summary>
/// Cross-client E2EE cryptography (PBKDF2-SHA256 + GZip + AES-256-GCM) compatible with
/// AuraCloud Web Portal (WebCrypto) and AuraBrowser, plus RFC 6238 TOTP.
/// </summary>
public static class VaultCryptoService
{
    private const int DefaultIterations = 600_000;
    private const int SaltBytes = 16;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int KeyBytes = 32;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static EncryptedEnvelope EncryptJson<T>(T value, string passphrase, int iterations = DefaultIterations)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions));
        var compressed = Compress(jsonBytes);
        var salt = RandomNumberGenerator.GetBytes(SaltBytes);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);

        var ciphertext = new byte[compressed.Length];
        var tag = new byte[TagBytes];

        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Encrypt(nonce, compressed, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return new EncryptedEnvelope
        {
            Version = 1,
            Kdf = "pbkdf2-sha256",
            Iterations = iterations,
            SaltBase64 = Convert.ToBase64String(salt),
            NonceBase64 = Convert.ToBase64String(nonce),
            TagBase64 = Convert.ToBase64String(tag),
            CiphertextBase64 = Convert.ToBase64String(ciphertext),
            Compressed = true
        };
    }

    public static T DecryptJson<T>(EncryptedEnvelope envelope, string passphrase)
    {
        var salt = Convert.FromBase64String(envelope.SaltBase64);
        var nonce = Convert.FromBase64String(envelope.NonceBase64);
        var tag = Convert.FromBase64String(envelope.TagBase64);
        var ciphertext = Convert.FromBase64String(envelope.CiphertextBase64);
        var iterations = envelope.Iterations > 0 ? envelope.Iterations : DefaultIterations;

        var key = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            KeyBytes);

        var plain = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagBytes);
            aes.Decrypt(nonce, ciphertext, tag, plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        if (envelope.Compressed)
            plain = Decompress(plain);

        var result = JsonSerializer.Deserialize<T>(Encoding.UTF8.GetString(plain), JsonOptions);
        return result ?? throw new InvalidDataException("Empty vault payload.");
    }

    public static (string Code, int RemainingSec)? GenerateTotp(string? rawSecret)
    {
        if (string.IsNullOrWhiteSpace(rawSecret))
            return null;

        var clean = rawSecret.Trim();
        if (clean.StartsWith("otpauth://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(clean, UriKind.Absolute, out var uri))
            {
                var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
                clean = query["secret"] ?? clean;
            }
        }

        var keyBytes = DecodeBase32(clean);
        if (keyBytes.Length == 0) return null;

        var epochSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var step = epochSec / 30;
        var remaining = (int)(30 - (epochSec % 30));

        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);

        using var hmac = new HMACSHA1(keyBytes);
        var hash = hmac.ComputeHash(counter);
        var offset = hash[^1] & 0x0F;
        var binary =
            ((hash[offset] & 0x7F) << 24) |
            ((hash[offset + 1] & 0xFF) << 16) |
            ((hash[offset + 2] & 0xFF) << 8) |
            (hash[offset + 3] & 0xFF);

        return ((binary % 1_000_000).ToString("D6"), remaining);
    }

    private static byte[] DecodeBase32(string input)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var cleaned = new string(input.ToUpperInvariant().Where(c => alphabet.Contains(c)).ToArray());
        var outBytes = new List<byte>(cleaned.Length * 5 / 8);
        int bits = 0, value = 0;
        foreach (var ch in cleaned)
        {
            value = (value << 5) | alphabet.IndexOf(ch);
            bits += 5;
            if (bits >= 8)
            {
                outBytes.Add((byte)((value >> (bits - 8)) & 0xFF));
                bits -= 8;
            }
        }
        return outBytes.ToArray();
    }

    private static byte[] Compress(byte[] data)
    {
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            gz.Write(data, 0, data.Length);
        return ms.ToArray();
    }

    private static byte[] Decompress(byte[] data)
    {
        using var src = new MemoryStream(data);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }
}
