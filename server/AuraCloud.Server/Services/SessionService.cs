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
    private readonly string _sessionsFilePath;
    private readonly object _persistLock = new();
    private readonly ConcurrentDictionary<string, SessionData> _sessions = new();

    public SessionService(ServerConfig config, CloudDataService cloudData)
    {
        _secret = string.IsNullOrWhiteSpace(config.SessionSecret)
            ? RandomNumberGenerator.GetBytes(32)
            : SHA256.HashData(Encoding.UTF8.GetBytes(config.SessionSecret));

        _sessionsFilePath = Path.Combine(cloudData.DataRoot, "sessions.json");
        LoadPersistedSessions();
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
        PruneAndSave();

        var payload = $"{sid}|{username}|{data.ExpiresAt.ToUnixTimeSeconds()}";
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var sig = Sign(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public string CreateBearerToken(string username, string userJwt)
    {
        var sid = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
        var expiresAt = DateTimeOffset.UtcNow.AddDays(90);
        _sessions[sid] = new SessionData
        {
            Username = username,
            UserJwt = userJwt,
            ExpiresAt = expiresAt
        };
        PruneAndSave();

        var payload = $"{sid}|{username}|{expiresAt.ToUnixTimeSeconds()}|bearer";
        var payloadB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
        var sig = Sign(payloadB64);
        return $"{payloadB64}.{sig}";
    }

    public SessionData? ValidateCookie(string? cookieValue)
    {
        var parsed = ParseAndVerifyToken(cookieValue);
        if (parsed is null) return null;

        if (_sessions.TryGetValue(parsed.Value.Sid, out var data))
            return data;

        return null;
    }

    public SessionData? ValidateBearer(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader))
            return null;
        if (!authorizationHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;

        var token = authorizationHeader["Bearer ".Length..].Trim();
        var parsed = ParseAndVerifyToken(token);
        if (parsed is null) return null;

        if (_sessions.TryGetValue(parsed.Value.Sid, out var existing))
            return existing;

        // Allow stateless HMAC-verified Bearer tokens after server restart for sync/vault/files
        if (parsed.Value.IsBearer)
        {
            return new SessionData
            {
                Username = parsed.Value.Username,
                UserJwt = string.Empty,
                ExpiresAt = parsed.Value.ExpiresAt
            };
        }

        return null;
    }

    public void RenameSessionUser(string oldUsername, string newUsername)
    {
        var changed = false;
        foreach (var kv in _sessions)
        {
            if (string.Equals(kv.Value.Username, oldUsername, StringComparison.OrdinalIgnoreCase))
            {
                kv.Value.Username = newUsername;
                changed = true;
            }
        }
        if (changed) PruneAndSave();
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
            if (_sessions.TryRemove(sid, out _))
                PruneAndSave();
        }
        catch { }
    }

    public void RemoveUserSessions(string username)
    {
        var removed = false;
        foreach (var kv in _sessions)
        {
            if (string.Equals(kv.Value.Username, username, StringComparison.OrdinalIgnoreCase))
            {
                if (_sessions.TryRemove(kv.Key, out _))
                    removed = true;
            }
        }
        if (removed) PruneAndSave();
    }

    private (string Sid, string Username, DateTimeOffset ExpiresAt, bool IsBearer)? ParseAndVerifyToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
            return null;

        var parts = token.Split('.');
        if (parts.Length != 2)
            return null;

        var expected = Sign(parts[0]);
        if (expected.Length != parts[1].Length ||
            !CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(expected),
                Encoding.ASCII.GetBytes(parts[1])))
            return null;

        try
        {
            var raw = Encoding.UTF8.GetString(Convert.FromBase64String(parts[0]));
            var fields = raw.Split('|');
            if (fields.Length is < 3 or > 4) return null;

            var sid = fields[0];
            var username = fields[1];
            var exp = long.Parse(fields[2]);
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(exp);
            if (expiresAt < DateTimeOffset.UtcNow)
            {
                _sessions.TryRemove(sid, out _);
                return null;
            }

            var isBearer = fields.Length == 4 && string.Equals(fields[3], "bearer", StringComparison.Ordinal);
            return (sid, username, expiresAt, isBearer);
        }
        catch
        {
            return null;
        }
    }

    private void LoadPersistedSessions()
    {
        try
        {
            if (!File.Exists(_sessionsFilePath)) return;
            var json = File.ReadAllText(_sessionsFilePath, Encoding.UTF8);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, SessionData>>(json);
            if (loaded is null) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var kv in loaded)
            {
                if (kv.Value.ExpiresAt > now)
                    _sessions[kv.Key] = kv.Value;
            }
        }
        catch { }
    }

    private void PruneAndSave()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var kv in _sessions)
        {
            if (kv.Value.ExpiresAt < now)
                _sessions.TryRemove(kv.Key, out _);
        }

        lock (_persistLock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_sessionsFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var json = JsonSerializer.Serialize(_sessions);
                var tmp = _sessionsFilePath + ".tmp";
                File.WriteAllText(tmp, json, Encoding.UTF8);
                File.Move(tmp, _sessionsFilePath, overwrite: true);
            }
            catch { }
        }
    }

    private string Sign(string data)
    {
        using var hmac = new HMACSHA256(_secret);
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(data)));
    }
}
