using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AuraCloud.Services;

public sealed record ApiUserCheckResult(
    bool Success,
    string? Description,
    long? QuotaSize,
    long? UsedBytes,
    long? DiskTotalBytes,
    long? DiskFreeBytes,
    string? ErrorMessage);

/// <summary>
/// Queries AuraCloud.Server REST API (/api/auth/login + /api/storage/stats) for verification and disk/quota stats.
/// </summary>
public sealed class AuraCloudApiClient : IDisposable
{
    public async Task<ApiUserCheckResult> CheckUserAsync(string baseUrl, string username, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
            return new ApiUserCheckResult(false, null, null, null, null, null, "Не указан адрес веб-портала AuraCloud.");

        try
        {
            var normalizedBase = baseUrl.Trim().TrimEnd('/');
            var cookies = new CookieContainer();
            using var handler = new HttpClientHandler { CookieContainer = cookies };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            var loginPayload = JsonSerializer.Serialize(new { username, password });
            using var loginContent = new StringContent(loginPayload, Encoding.UTF8, "application/json");
            using var loginResp = await http.PostAsync($"{normalizedBase}/api/auth/login", loginContent, ct);
            if (!loginResp.IsSuccessStatusCode)
            {
                return new ApiUserCheckResult(false, null, null, null, null, null,
                    loginResp.StatusCode == HttpStatusCode.Unauthorized
                        ? "Неверный логин или пароль."
                        : $"Сервер вернул HTTP {(int)loginResp.StatusCode}");
            }

            var loginJson = await loginResp.Content.ReadAsStringAsync(ct);
            string? description = null;
            using (var loginDoc = JsonDocument.Parse(loginJson))
            {
                if (loginDoc.RootElement.TryGetProperty("user", out var u) &&
                    u.TryGetProperty("description", out var descEl) &&
                    descEl.ValueKind == JsonValueKind.String)
                {
                    description = descEl.GetString();
                }
            }

            using var statsResp = await http.GetAsync($"{normalizedBase}/api/storage/stats", ct);
            if (!statsResp.IsSuccessStatusCode)
            {
                return new ApiUserCheckResult(true, description, null, null, null, null, null);
            }

            var statsJson = await statsResp.Content.ReadAsStringAsync(ct);
            using var statsDoc = JsonDocument.Parse(statsJson);
            var root = statsDoc.RootElement;

            long? quotaSize = root.TryGetProperty("quotaSize", out var qs) && qs.TryGetInt64(out var qv) ? qv : null;
            long? usedBytes = root.TryGetProperty("usedBytes", out var ub) && ub.TryGetInt64(out var uv) ? uv : null;
            long? diskTotal = root.TryGetProperty("diskTotalBytes", out var dt) && dt.TryGetInt64(out var dtv) ? dtv : null;
            long? diskFree = root.TryGetProperty("diskFreeBytes", out var df) && df.TryGetInt64(out var dfv) ? dfv : null;

            return new ApiUserCheckResult(true, description, quotaSize, usedBytes, diskTotal, diskFree, null);
        }
        catch (Exception ex)
        {
            return new ApiUserCheckResult(false, null, null, null, null, null, ex.Message);
        }
    }

    public void Dispose()
    {
    }
}
