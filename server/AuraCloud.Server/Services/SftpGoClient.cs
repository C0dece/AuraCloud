using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuraCloud.Server.Models;
using Org.BouncyCastle.Crypto.Generators;

namespace AuraCloud.Server.Services;

public sealed class SftpGoClient
{
    private static readonly TimeSpan UserCacheTtl = TimeSpan.FromSeconds(5);
    private readonly HttpClient _http;
    private readonly ServerConfig _config;
    private readonly SemaphoreSlim _adminGate = new(1, 1);
    private readonly ConcurrentDictionary<string, (JsonElement User, DateTimeOffset Expires)> _userCache = new(StringComparer.OrdinalIgnoreCase);
    private string? _adminJwt;
    private DateTimeOffset _adminJwtExpires = DateTimeOffset.MinValue;

    public SftpGoClient(ServerConfig config)
    {
        _config = config;
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            MaxConnectionsPerServer = 64
        };
        _http = new HttpClient(handler)
        {
            BaseAddress = new Uri(config.SftpGoApiUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    public void InvalidateUserCache(string? username = null)
    {
        if (string.IsNullOrWhiteSpace(username))
            _userCache.Clear();
        else
            _userCache.TryRemove(username, out _);
    }

    public async Task<string?> AuthenticateUserAsync(string username, string password, string? clientIp, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/user/token");
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        if (!string.IsNullOrWhiteSpace(clientIp))
            req.Headers.TryAddWithoutValidation("X-Forwarded-For", clientIp);

        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.TryGetProperty("access_token", out var tok) ? tok.GetString() : null;
    }

    public async Task<JsonElement?> GetUserByAdminAsync(string username, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (_userCache.TryGetValue(username, out var cached) && cached.Expires > now)
            return cached.User;

        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var cloned = doc.RootElement.Clone();
        _userCache[username] = (cloned, now.Add(UserCacheTtl));
        return cloned;
    }

    public async Task<JsonElement> ListUsersAsync(CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/users?limit=500");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task<(bool Ok, string? Error)> CreateUserAsync(object payload, CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v2/users");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<(bool Ok, string? Error)> UpdateUserAsync(string username, object payload, CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode)
        {
            InvalidateUserCache(username);
            return (true, null);
        }
        return (false, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<(bool Ok, string? Error)> DeleteUserAsync(string username, CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode)
        {
            InvalidateUserCache(username);
            return (true, null);
        }
        return (false, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<(bool Ok, string? Error)> RenameUserPreservingPasswordAsync(
        string oldUsername,
        string newUsername,
        CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var dumpReq = new HttpRequestMessage(HttpMethod.Get, "/api/v2/dumpdata?output-data=1");
        dumpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var dumpResp = await _http.SendAsync(dumpReq, ct);
        if (!dumpResp.IsSuccessStatusCode)
            return (false, $"Не удалось выгрузить профиль пользователя ({(int)dumpResp.StatusCode}).");

        using var dumpDoc = JsonDocument.Parse(await dumpResp.Content.ReadAsStringAsync(ct));
        if (!dumpDoc.RootElement.TryGetProperty("users", out var usersArr) || usersArr.ValueKind != JsonValueKind.Array)
            return (false, "В дампе SFTPGo отсутствует список пользователей.");

        Dictionary<string, JsonElement>? target = null;
        foreach (var item in usersArr.EnumerateArray())
        {
            if (item.TryGetProperty("username", out var un) &&
                string.Equals(un.GetString(), oldUsername, StringComparison.OrdinalIgnoreCase))
            {
                target = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.GetRawText());
                break;
            }
        }

        if (target is null)
            return (false, "Исходный пользователь не найден.");

        target.Remove("id");
        using var nameDoc = JsonDocument.Parse(JsonSerializer.Serialize(newUsername));
        target["username"] = nameDoc.RootElement.Clone();

        var loadPayload = JsonSerializer.Serialize(new { users = new[] { target } });
        using var loadReq = new HttpRequestMessage(HttpMethod.Post, "/api/v2/loaddata?mode=1");
        loadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        loadReq.Content = new StringContent(loadPayload, Encoding.UTF8, "application/json");
        using var loadResp = await _http.SendAsync(loadReq, ct);
        if (!loadResp.IsSuccessStatusCode)
            return (false, $"Не удалось создать пользователя «{newUsername}»: {await loadResp.Content.ReadAsStringAsync(ct)}");

        var (delOk, delErr) = await DeleteUserAsync(oldUsername, ct);
        if (!delOk)
            return (false, $"Новый пользователь создан, но не удалось удалить старого: {delErr}");

        InvalidateUserCache(oldUsername);
        InvalidateUserCache(newUsername);
        return (true, null);
    }

    public async Task<JsonElement> GetConnectionsAsync(CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/connections");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task<JsonElement> GetDefenderHostsAsync(CancellationToken ct, bool onlyBanned = false)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/defender/hosts");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return JsonDocument.Parse("[]").RootElement.Clone();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!onlyBanned || doc.RootElement.ValueKind != JsonValueKind.Array)
            return doc.RootElement.Clone();

        var bannedList = doc.RootElement.EnumerateArray().Where(IsHostActivelyBanned).Select(e => e.Clone()).ToList();
        using var filtered = JsonDocument.Parse(JsonSerializer.Serialize(bannedList));
        return filtered.RootElement.Clone();
    }

    private static bool IsHostActivelyBanned(JsonElement host)
    {
        if (!host.TryGetProperty("ban_time", out var bt))
            return false;
        if (bt.ValueKind == JsonValueKind.String)
        {
            var s = bt.GetString();
            return !string.IsNullOrWhiteSpace(s) &&
                   DateTimeOffset.TryParse(s, out var dt) &&
                   dt > DateTimeOffset.UtcNow;
        }
        return false;
    }

    public async Task<string?> ResolveCanonicalUsernameAsync(string inputUsername, CancellationToken ct)
    {
        var users = await ListUsersAsync(ct);
        if (users.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in users.EnumerateArray())
            {
                if (u.TryGetProperty("username", out var un) &&
                    string.Equals(un.GetString(), inputUsername, StringComparison.OrdinalIgnoreCase))
                {
                    return un.GetString();
                }
            }
        }
        return null;
    }

    public async Task<bool> IsIpBannedAsync(string clientIp, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(clientIp)) return false;
        var hosts = await GetDefenderHostsAsync(ct, onlyBanned: true);
        if (hosts.ValueKind != JsonValueKind.Array) return false;
        foreach (var h in hosts.EnumerateArray())
        {
            if (h.TryGetProperty("ip", out var ipP) &&
                string.Equals(ipP.GetString(), clientIp, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<bool> UnbanDefenderHostAsync(string hostIdOrIp, CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        var targetId = hostIdOrIp.Trim();
        if (targetId.Contains('.') || targetId.Contains(':'))
        {
            var hosts = await GetDefenderHostsAsync(ct);
            string? matchedId = null;
            if (hosts.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in hosts.EnumerateArray())
                {
                    if (h.TryGetProperty("ip", out var ipP) &&
                        string.Equals(ipP.GetString(), targetId, StringComparison.OrdinalIgnoreCase) &&
                        h.TryGetProperty("id", out var idP))
                    {
                        matchedId = idP.GetString();
                        break;
                    }
                }
            }
            targetId = matchedId ?? Convert.ToHexString(Encoding.ASCII.GetBytes(targetId)).ToLowerInvariant();
        }

        using var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v2/defender/hosts/{Uri.EscapeDataString(targetId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<JsonElement> ListFoldersAsync(CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/folders?limit=500");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return JsonDocument.Parse("[]").RootElement.Clone();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task<List<Dictionary<string, object>>> EnsureVirtualFoldersPayloadAsync(
        IReadOnlyList<VirtualFolderDto>? folders,
        CancellationToken ct)
    {
        var result = new List<Dictionary<string, object>>();
        if (folders is null || folders.Count == 0)
            return result;

        var jwt = await GetAdminJwtAsync(ct);
        var existingRaw = await ListFoldersAsync(ct);
        var byMappedPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (existingRaw.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in existingRaw.EnumerateArray())
            {
                var fname = f.TryGetProperty("name", out var np) ? np.GetString() : null;
                var mpath = f.TryGetProperty("mapped_path", out var mp) ? mp.GetString() : null;
                if (!string.IsNullOrWhiteSpace(fname) && !string.IsNullOrWhiteSpace(mpath))
                {
                    byMappedPath[NormalizePhysicalKey(mpath)] = fname;
                }
            }
        }

        var usedVirtualPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var vf in folders)
        {
            if (string.IsNullOrWhiteSpace(vf.VirtualPath) || string.IsNullOrWhiteSpace(vf.MappedPath))
                continue;

            var vpath = "/" + vf.VirtualPath.Replace('\\', '/').Trim().Trim('/');
            if (vpath == "/" || vpath.Split('/').Any(seg => seg is "." or ".."))
                throw new InvalidOperationException($"Недопустимый виртуальный путь раздела: «{vf.VirtualPath}».");
            if (!usedVirtualPaths.Add(vpath))
                throw new InvalidOperationException($"Дублирующийся виртуальный путь раздела: «{vpath}».");

            var mapped = NormalizePhysicalPath(vf.MappedPath);
            Directory.CreateDirectory(mapped);
            var key = NormalizePhysicalKey(mapped);

            if (!byMappedPath.TryGetValue(key, out var folderName))
            {
                var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(key));
                folderName = "aura_vf_" + Convert.ToHexString(hashBytes)[..12].ToLowerInvariant();
                var createPayload = new
                {
                    name = folderName,
                    mapped_path = mapped,
                    description = $"AuraCloud ({vpath})"
                };
                using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v2/folders");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
                req.Content = new StringContent(JsonSerializer.Serialize(createPayload), Encoding.UTF8, "application/json");
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var errBody = await resp.Content.ReadAsStringAsync(ct);
                    // Handle already-existing folder with same name cleanly
                    if (!errBody.Contains("already exists", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException($"Не удалось зарегистрировать раздел {mapped}: {errBody}");
                }
                byMappedPath[key] = folderName;
            }

            result.Add(new Dictionary<string, object>
            {
                ["name"] = folderName,
                ["virtual_path"] = vpath,
                ["quota_size"] = -1,
                ["quota_files"] = -1
            });
        }

        return result;
    }

    private static string NormalizePhysicalPath(string raw)
    {
        var full = Path.GetFullPath(raw.Trim());
        var root = Path.GetPathRoot(full);
        return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
            ? full
            : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static string NormalizePhysicalKey(string raw)
    {
        var p = NormalizePhysicalPath(raw);
        return p.ToLowerInvariant();
    }

    public async Task<bool> CheckHealthAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync("/healthz", ct);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task<JsonElement> ListUserSharesAsync(string userJwt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/user/shares");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userJwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return JsonDocument.Parse("[]").RootElement.Clone();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
    }

    public async Task<(bool Ok, string Body)> CreateUserShareAsync(string userJwt, object payload, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v2/user/shares");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userJwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        return (resp.IsSuccessStatusCode, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<bool> DeleteUserShareAsync(string userJwt, string shareId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v2/user/shares/{Uri.EscapeDataString(shareId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", userJwt);
        using var resp = await _http.SendAsync(req, ct);
        return resp.IsSuccessStatusCode;
    }

    public async Task<JsonElement?> GetShareByAdminAsync(string shareId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(shareId))
            return null;

        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/dumpdata?output-data=1");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            return null;

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (!doc.RootElement.TryGetProperty("shares", out var sharesEl) || sharesEl.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var item in sharesEl.EnumerateArray())
        {
            if (item.TryGetProperty("id", out var idEl) &&
                string.Equals(idEl.GetString(), shareId, StringComparison.Ordinal))
            {
                return item.Clone();
            }
        }
        return null;
    }

    public async Task<bool> VerifySharePasswordAsync(string shareId, string? storedHash, string password, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(storedHash))
            return true;

        if (storedHash.StartsWith("$2", StringComparison.Ordinal))
        {
            try
            {
                return OpenBsdBCrypt.CheckPassword(storedHash, password.ToCharArray());
            }
            catch
            {
                return false;
            }
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"/web/shares/{Uri.EscapeDataString(shareId)}");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($":{password}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (resp.StatusCode is System.Net.HttpStatusCode.OK or System.Net.HttpStatusCode.Found)
                return true;
        }
        catch { }
        return false;
    }

    public async Task IncrementShareTokensAsync(string shareId, CancellationToken ct)
    {
        try
        {
            var share = await GetShareByAdminAsync(shareId, ct);
            if (share is null)
                return;

            var dict = new Dictionary<string, object?>();
            foreach (var prop in share.Value.EnumerateObject())
                dict[prop.Name] = JsonSerializer.Deserialize<object?>(prop.Value.GetRawText());

            var currentUsed = share.Value.TryGetProperty("used_tokens", out var uEl) && uEl.TryGetInt64(out var u) ? u : 0;
            dict["used_tokens"] = currentUsed + 1;

            var jwt = await GetAdminJwtAsync(ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v2/loaddata?mode=2");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            req.Content = new StringContent(JsonSerializer.Serialize(new { shares = new[] { dict } }), Encoding.UTF8, "application/json");
            using var _ = await _http.SendAsync(req, ct);
        }
        catch { }
    }

    private async Task<string> GetAdminJwtAsync(CancellationToken ct)
    {
        await _adminGate.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(_adminJwt) && DateTimeOffset.UtcNow < _adminJwtExpires)
                return _adminJwt;

            if (string.IsNullOrWhiteSpace(_config.sftpGoAdminUsernameOrDefault()) ||
                string.IsNullOrWhiteSpace(_config.SftpGoAdminPassword))
            {
                throw new InvalidOperationException("В server.json не заданы SftpGoAdminUsername / SftpGoAdminPassword.");
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v2/token");
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_config.SftpGoAdminUsername}:{_config.SftpGoAdminPassword}"));
            req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);

            using var resp = await _http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            _adminJwt = doc.RootElement.GetProperty("access_token").GetString()
                ?? throw new InvalidOperationException("SFTPGo не вернул access_token.");
            _adminJwtExpires = DateTimeOffset.UtcNow.AddMinutes(15);
            return _adminJwt;
        }
        finally
        {
            _adminGate.Release();
        }
    }
}

file static class ConfigExt
{
    public static string sftpGoAdminUsernameOrDefault(this ServerConfig c) => c.SftpGoAdminUsername;
}
