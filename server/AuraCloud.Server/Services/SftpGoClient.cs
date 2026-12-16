using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AuraCloud.Server.Models;

namespace AuraCloud.Server.Services;

public sealed class SftpGoClient
{
    private readonly HttpClient _http;
    private readonly ServerConfig _config;
    private readonly SemaphoreSlim _adminGate = new(1, 1);
    private string? _adminJwt;
    private DateTimeOffset _adminJwtExpires = DateTimeOffset.MinValue;

    public SftpGoClient(ServerConfig config)
    {
        _config = config;
        _http = new HttpClient
        {
            BaseAddress = new Uri(config.SftpGoApiUrl.TrimEnd('/')),
            Timeout = TimeSpan.FromSeconds(15)
        };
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
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return null;
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        return doc.RootElement.Clone();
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
        if (resp.IsSuccessStatusCode) return (true, null);
        return (false, await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task<(bool Ok, string? Error)> DeleteUserAsync(string username, CancellationToken ct)
    {
        var jwt = await GetAdminJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode) return (true, null);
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

    public async Task<HttpResponseMessage> ProxyShareRequestAsync(HttpContext ctx, CancellationToken ct)
    {
        var target = _config.SftpGoApiUrl.TrimEnd('/') + ctx.Request.Path + ctx.Request.QueryString;
        var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
        if (ctx.Request.ContentLength > 0 || ctx.Request.Method == "POST")
        {
            req.Content = new StreamContent(ctx.Request.Body);
            if (!string.IsNullOrEmpty(ctx.Request.ContentType))
                req.Content.Headers.TryAddWithoutValidation("Content-Type", ctx.Request.ContentType);
        }
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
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
