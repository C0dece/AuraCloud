using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AuraCloud.Models;

namespace AuraCloud.Services;

public sealed record ApiUserCheckResult(
    bool Success,
    string? Description,
    long? QuotaSize,
    long? UsedBytes,
    long? DiskTotalBytes,
    long? DiskFreeBytes,
    string? ErrorMessage,
    HttpStatusCode? StatusCode = null,
    string? LanHost = null,
    string? LanWebUrl = null,
    List<ServerDiskStat>? Disks = null,
    List<ServerMountPoint>? Mounts = null,
    string? CanonicalUsername = null);

public sealed record RemoteFileEntry(
    string Name,
    string Path,
    bool IsDir,
    long Size);

public sealed record DownloadProbeResult(
    long TotalBytes,
    string? ETag);

public sealed class AuraCloudSession : IDisposable
{
    public HttpClient Http { get; }
    public string BaseUrl { get; }
    public string? LoginBody { get; }

    public AuraCloudSession(HttpClient http, string baseUrl, string? loginBody)
    {
        Http = http;
        BaseUrl = baseUrl;
        LoginBody = loginBody;
    }

    public void Dispose() => Http.Dispose();
}

/// <summary>
/// Queries AuraCloud.Server REST API for auth, stats, listing and resumable Range downloads.
/// </summary>
public sealed class AuraCloudApiClient : IDisposable
{
    public async Task<AuraCloudSession> OpenSessionAsync(
        string baseUrl,
        string username,
        string password,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var normalizedBase = baseUrl.Trim().TrimEnd('/');
        var cookies = new CookieContainer();
        var handler = new SocketsHttpHandler
        {
            CookieContainer = cookies,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),
            MaxConnectionsPerServer = 8
        };
        var http = new HttpClient(handler)
        {
            Timeout = timeout ?? Timeout.InfiniteTimeSpan
        };

        try
        {
            var loginPayload = JsonSerializer.Serialize(new { username, password });
            using var loginContent = new StringContent(loginPayload, Encoding.UTF8, "application/json");
            using var loginResp = await http.PostAsync($"{normalizedBase}/api/auth/login", loginContent, ct);
            if (!loginResp.IsSuccessStatusCode)
            {
                var msg = loginResp.StatusCode == HttpStatusCode.Unauthorized
                    ? "Неверный логин или пароль."
                    : $"Сервер вернул HTTP {(int)loginResp.StatusCode}";
                throw new HttpRequestException(msg, null, loginResp.StatusCode);
            }

            var loginBody = await loginResp.Content.ReadAsStringAsync(ct);
            return new AuraCloudSession(http, normalizedBase, loginBody);
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    public async Task<ApiUserCheckResult> CheckUserAsync(string baseUrl, string username, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new ApiUserCheckResult(false, null, null, null, null, null, "Не указан адрес веб-портала AuraCloud.");

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            var linkedCt = timeoutCts.Token;

            using var session = await OpenSessionAsync(baseUrl, username, password, TimeSpan.FromSeconds(10), linkedCt);
            var http = session.Http;
            var normalizedBase = session.BaseUrl;

            string? description = null;
            string? canonicalUsername = null;
            if (!string.IsNullOrWhiteSpace(session.LoginBody))
            {
                using var loginDoc = JsonDocument.Parse(session.LoginBody);
                if (loginDoc.RootElement.TryGetProperty("user", out var u))
                {
                    if (u.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String)
                        description = descEl.GetString();
                    if (u.TryGetProperty("username", out var unameEl) && unameEl.ValueKind == JsonValueKind.String)
                        canonicalUsername = unameEl.GetString();
                }
            }

            string? lanHost = null;
            string? lanWebUrl = null;
            try
            {
                using var meResp = await http.GetAsync($"{normalizedBase}/api/auth/me", linkedCt);
                if (meResp.IsSuccessStatusCode)
                {
                    using var meDoc = JsonDocument.Parse(await meResp.Content.ReadAsStringAsync(linkedCt));
                    if (meDoc.RootElement.TryGetProperty("endpoints", out var ep))
                    {
                        if (ep.TryGetProperty("lanHost", out var lh) && lh.ValueKind == JsonValueKind.String)
                            lanHost = lh.GetString();
                        if (ep.TryGetProperty("lanWebUrl", out var lwu) && lwu.ValueKind == JsonValueKind.String)
                            lanWebUrl = lwu.GetString();
                    }
                }
            }
            catch { }

            using var statsResp = await http.GetAsync($"{normalizedBase}/api/storage/stats", linkedCt);
            if (!statsResp.IsSuccessStatusCode)
            {
                return new ApiUserCheckResult(true, description, null, null, null, null, null, HttpStatusCode.OK, lanHost, lanWebUrl, null, null, canonicalUsername);
            }

            var statsJson = await statsResp.Content.ReadAsStringAsync(linkedCt);
            using var statsDoc = JsonDocument.Parse(statsJson);
            var root = statsDoc.RootElement;

            long? quotaSize = root.TryGetProperty("quotaSize", out var qs) && qs.TryGetInt64(out var qv) ? qv : null;
            long? usedBytes = root.TryGetProperty("usedBytes", out var ub) && ub.TryGetInt64(out var uv) ? uv : null;
            long? diskTotal = root.TryGetProperty("diskTotalBytes", out var dt) && dt.TryGetInt64(out var dtv) ? dtv : null;
            long? diskFree = root.TryGetProperty("diskFreeBytes", out var df) && df.TryGetInt64(out var dfv) ? dfv : null;

            var disks = new List<ServerDiskStat>();
            if (root.TryGetProperty("disks", out var disksEl) && disksEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var d in disksEl.EnumerateArray())
                {
                    var dRoot = d.TryGetProperty("root", out var rp) ? rp.GetString() ?? "" : "";
                    var dLabel = d.TryGetProperty("label", out var lp) ? lp.GetString() ?? dRoot : dRoot;
                    var dTotal = d.TryGetProperty("totalBytes", out var tp) && tp.TryGetInt64(out var tv) ? tv : 0;
                    var dFree = d.TryGetProperty("freeBytes", out var fp) && fp.TryGetInt64(out var fv) ? fv : 0;
                    var dUsed = d.TryGetProperty("usedBytes", out var up) && up.TryGetInt64(out var uval) ? uval : Math.Max(0, dTotal - dFree);
                    var mList = new List<string>();
                    if (d.TryGetProperty("mounts", out var mp) && mp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var m in mp.EnumerateArray())
                            if (m.GetString() is string ms) mList.Add(ms);
                    }
                    disks.Add(new ServerDiskStat { Root = dRoot, Label = dLabel, TotalBytes = dTotal, FreeBytes = dFree, UsedBytes = dUsed, Mounts = mList });
                }
            }

            var mounts = new List<ServerMountPoint>();
            if (root.TryGetProperty("mounts", out var mountsEl) && mountsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in mountsEl.EnumerateArray())
                {
                    mounts.Add(new ServerMountPoint
                    {
                        Name = m.TryGetProperty("name", out var np) ? np.GetString() ?? "" : "",
                        VirtualPath = m.TryGetProperty("virtualPath", out var vp) ? vp.GetString() ?? "/" : "/",
                        MappedPath = m.TryGetProperty("mappedPath", out var mp) ? mp.GetString() ?? "" : "",
                        DriveRoot = m.TryGetProperty("driveRoot", out var drp) ? drp.GetString() ?? "" : "",
                        TotalBytes = m.TryGetProperty("totalBytes", out var tp) && tp.TryGetInt64(out var tv) ? tv : 0,
                        FreeBytes = m.TryGetProperty("freeBytes", out var fp) && fp.TryGetInt64(out var fv) ? fv : 0
                    });
                }
            }

            return new ApiUserCheckResult(true, description, quotaSize, usedBytes, diskTotal, diskFree, null, HttpStatusCode.OK, lanHost, lanWebUrl, disks, mounts, canonicalUsername);
        }
        catch (HttpRequestException ex)
        {
            return new ApiUserCheckResult(false, null, null, null, null, null, ex.Message, ex.StatusCode);
        }
        catch (Exception ex)
        {
            return new ApiUserCheckResult(false, null, null, null, null, null, ex.Message);
        }
    }

    public async Task<List<RemoteFileEntry>> ListFilesAsync(AuraCloudSession session, string remotePath, CancellationToken ct = default)
    {
        var url = $"{session.BaseUrl}/api/files/list?path={Uri.EscapeDataString(remotePath)}";
        using var resp = await session.Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var result = new List<RemoteFileEntry>();
        if (!doc.RootElement.TryGetProperty("items", out var itemsEl) || itemsEl.ValueKind != JsonValueKind.Array)
            return result;

        foreach (var el in itemsEl.EnumerateArray())
        {
            var name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var path = el.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
            var isDir = el.TryGetProperty("isDir", out var d) && d.GetBoolean();
            var size = el.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
            if (!string.IsNullOrEmpty(path))
                result.Add(new RemoteFileEntry(name, path, isDir, size));
        }

        return result;
    }

    public async Task<DownloadProbeResult> ProbeFileAsync(AuraCloudSession session, string remotePath, CancellationToken ct = default)
    {
        var url = $"{session.BaseUrl}/api/files/download?path={Uri.EscapeDataString(remotePath)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 0);

        using var resp = await session.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // Empty (0-byte) file returns 416 on bytes=0-0
            var totalLen = resp.Content.Headers.ContentRange?.Length ?? 0;
            var etag416 = resp.Headers.ETag?.ToString();
            return new DownloadProbeResult(totalLen, etag416);
        }

        resp.EnsureSuccessStatusCode();
        var length = resp.Content.Headers.ContentRange?.Length
            ?? resp.Content.Headers.ContentLength
            ?? 0;
        var etag = resp.Headers.ETag?.ToString();
        return new DownloadProbeResult(length, etag);
    }

    public async Task<(bool HasVault, long Revision)?> GetVaultRevisionAsync(
        AuraCloudSession session,
        CancellationToken ct = default)
    {
        using var resp = await session.Http.GetAsync($"{session.BaseUrl}/api/vault/rev", ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        var has = root.TryGetProperty("hasVault", out var hEl) && hEl.ValueKind == JsonValueKind.True;
        var rev = root.TryGetProperty("revision", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : 0;
        return (has, rev);
    }

    public async Task<(EncryptedEnvelope? Envelope, long Revision, DateTimeOffset? UpdatedUtc)> GetVaultStateAsync(
        AuraCloudSession session,
        CancellationToken ct = default)
    {
        using var resp = await session.Http.GetAsync($"{session.BaseUrl}/api/vault/state", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;
        EncryptedEnvelope? env = null;
        if (root.TryGetProperty("envelope", out var envEl) && envEl.ValueKind == JsonValueKind.Object)
        {
            env = JsonSerializer.Deserialize<EncryptedEnvelope>(envEl.GetRawText(), VaultCryptoService.JsonOptions);
        }
        var rev = root.TryGetProperty("revision", out var revEl) && revEl.TryGetInt64(out var rv) ? rv : 0;
        DateTimeOffset? upd = root.TryGetProperty("updatedUtc", out var uEl) && uEl.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(uEl.GetString(), out var dt) ? dt : null;
        return (env, rev, upd);
    }

    public async Task<(bool Conflict, long Revision, DateTimeOffset? UpdatedUtc, EncryptedEnvelope? ConflictEnvelope)> PutVaultStateAsync(
        AuraCloudSession session,
        EncryptedEnvelope envelope,
        long? expectedRevision,
        string deviceId,
        string deviceName,
        string? recoveryPassphrase = null,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            envelope,
            expectedRevision,
            deviceId,
            deviceName,
            recoveryPassphrase
        }, VaultCryptoService.JsonOptions);

        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await session.Http.PutAsync($"{session.BaseUrl}/api/vault/state", content, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            using var cDoc = JsonDocument.Parse(body);
            var cur = cDoc.RootElement.TryGetProperty("current", out var curEl) ? curEl : cDoc.RootElement;
            EncryptedEnvelope? cEnv = cur.TryGetProperty("envelope", out var eEl) && eEl.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<EncryptedEnvelope>(eEl.GetRawText(), VaultCryptoService.JsonOptions)
                : null;
            var cRev = cur.TryGetProperty("revision", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : 0;
            return (true, cRev, null, cEnv);
        }

        resp.EnsureSuccessStatusCode();
        using var okDoc = JsonDocument.Parse(body);
        var rev = okDoc.RootElement.TryGetProperty("revision", out var okRev) && okRev.TryGetInt64(out var okRv) ? okRv : 0;
        DateTimeOffset? upd = okDoc.RootElement.TryGetProperty("updatedUtc", out var okU) && okU.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(okU.GetString(), out var dt) ? dt : null;
        return (false, rev, upd, null);
    }

    public async Task SyncVaultRecoveryAsync(
        AuraCloudSession session,
        string passphrase,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(passphrase)) return;
        var payload = JsonSerializer.Serialize(new { passphrase }, VaultCryptoService.JsonOptions);
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await session.Http.PostAsync($"{session.BaseUrl}/api/vault/recovery-sync", content, ct);
        resp.EnsureSuccessStatusCode();
    }

    public void Dispose()
    {
    }
}
