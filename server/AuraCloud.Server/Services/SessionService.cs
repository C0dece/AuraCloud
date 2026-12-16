using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuraCloud.Server.Models;

namespace AuraCloud.Server.Services;

public sealed class SessionData
{
    public required string Username { get; set; }
    public required string UserJwt { get; set; }
    public required DateTimeOffset ExpiresAt { get; init; }
}

public sealed class SessionService
{
    public const string CookieName = "auracloud_session";
    private readonly byte[] _secret;
    private readonly ConcurrentDictionary<string, SessionData> _sessions = new();

    public SessionService(ServerConfig config)
    {
        if (string.IsNullOrWhiteSpace(config.SessionSecret))
        {
            _secret = RandomNumberGenerator.GetBytes(32);
        }
        else
        {
            _secret = SHA256.HashData(Encoding.UTF8.GetBytes(config.SessionSecret));
        }
    }

    public string CreateSession(string username, string userJwt)
    {
        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var data = new SessionData
        {
            Username = username,
            UserJwt = userJwt,
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7)
        };
        _sessions[sid] = data;

        // Clean expired sessions opportunistically
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAt < DateTimeOffset.UtcNow)
                _sessions.TryRemove(kv.Key, out _);
        }

        var payload = $"{sid}|{username}|{data.ExpiresAt.ToUnixTimeSeconds()}";
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var sig = Sign(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public SessionData? ValidateCookie(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue))
            return null;

        var parts = cookieValue.Split('.');
        if (parts.Length != 2)
            return null;

        if (!CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Sign(parts[0])),
            Encoding.ASCII.GetBytes(parts[1])))
            return null;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
            var fields = raw.Split('|');
            if (fields.Length != 3) return null;

            var sid = fields[0];
            var exp = long.Parse(fields[2]);
            if (DateTimeOffset.FromUnixTimeSeconds(exp) < DateTimeOffset.UtcNow)
            {
                _sessions.TryRemove(sid, out _);
                return null;
            }

            if (_sessions.TryGetValue(sid, out var data))
                return data;
        }
        catch
        {
            return null;
        }

        return null;
    }

    public void RenameSessionUser(string oldUsername, string newUsername)
    {
        foreach (var kv in _sessions)
        {
            if (string.Equals(kv.Value.Username, oldUsername, StringComparison.OrdinalIgnoreCase))
                kv.Value.Username = newUsername;
        }
    }

    public void RemoveSession(string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(cookieValue)) return;
        var parts = cookieValue.Split('.');
        if (parts.Length != 2) return;
        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
            var sid = raw.Split('|')[0];
            _sessions.TryRemove(sid, out _);
        }
        catch { }
    }

    private string Sign(string data)
    {
        using var hmac = new HMACSHA256(_secret);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)));
    }
}
