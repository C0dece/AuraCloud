using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraCloud.Models;
using Microsoft.Win32;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace AuraCloud.ServerManager.Services;

public sealed class LocalServerConfig
{
    [JsonPropertyName("listenUrl")] public string ListenUrl { get; set; } = "http://127.0.0.1:18090";
    [JsonPropertyName("publicWebUrl")] public string PublicWebUrl { get; set; } = "";
    [JsonPropertyName("publicWebDavUrl")] public string PublicWebDavUrl { get; set; } = "";
    [JsonPropertyName("publicSftpHost")] public string PublicSftpHost { get; set; } = "";
    [JsonPropertyName("publicSftpPort")] public int PublicSftpPort { get; set; } = 2022;
    [JsonPropertyName("sftpGoApiUrl")] public string SftpGoApiUrl { get; set; } = "http://127.0.0.1:18080";
    [JsonPropertyName("sftpGoAdminUsername")] public string SftpGoAdminUsername { get; set; } = "";
    [JsonPropertyName("sftpGoAdminPassword")] public string SftpGoAdminPassword { get; set; } = "";
    [JsonPropertyName("storageRoot")] public string StorageRoot { get; set; } = @"D:\Storage";
    [JsonPropertyName("localLanHost")] public string LocalLanHost { get; set; } = "";
    [JsonPropertyName("caddyExe")] public string CaddyExe { get; set; } = "";
    [JsonPropertyName("caddyConfig")] public string CaddyConfig { get; set; } = "";
    [JsonPropertyName("caddyTaskName")] public string CaddyTaskName { get; set; } = "";
    [JsonPropertyName("adminUsers")] public List<string> AdminUsers { get; set; } = new();
    [JsonPropertyName("githubRepo")] public string GithubRepo { get; set; } = "C0dece/AuraCloud";
    [JsonPropertyName("updateChannel")] public string UpdateChannel { get; set; } = "stable";
    [JsonPropertyName("serviceName")] public string ServiceName { get; set; } = "AuraCloudServer";
}

public sealed record ServiceStateItem(string Name, string DisplayName, string StatusText, bool IsRunning, bool CanControl);
public sealed record ActiveConnItem(string Username, string Protocol, string RemoteAddr, string Duration);
public sealed record DefenderBanItem(string Id, string Ip, int Score);
public sealed record StorageEntryItem(
    string Name,
    bool IsDir,
    string KindLabel,
    long SizeBytes,
    string SizeLabel,
    string ModifiedLabel,
    string FullPath,
    string VirtualPath);

public sealed record ShareLinkItem(
    string Id,
    string Name,
    string Username,
    int Scope,
    string ScopeLabel,
    List<string> Paths,
    string PathsLabel,
    long ExpiresAtMs,
    string ExpiresLabel,
    int TokensUsed,
    int MaxTokens,
    string ShareUrl,
    bool IsActive);

public sealed record ServerUserItem(
    string Username,
    int Status,
    string HomeDir,
    string PermissionsLabel,
    string PermissionPreset,
    long QuotaGb,
    string QuotaLabel,
    bool IsPortalAdmin,
    string? Description);

public sealed class MonitorSnapshot
{
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
    public bool PortalHealthy { get; init; }
    public bool SftpGoHealthy { get; init; }
    public bool CaddyRunning { get; init; }
    public string ServerVersion { get; init; } = "—";
    public string? LanHost { get; init; }
    public List<ServiceStateItem> Services { get; init; } = new();
    public long DiskTotalBytes { get; init; }
    public long DiskFreeBytes { get; init; }
    public List<ActiveConnItem> Connections { get; init; } = new();
    public List<DefenderBanItem> DefenderBans { get; init; } = new();
    public List<ServerUserItem> Users { get; init; } = new();
    public List<ShareLinkItem> Shares { get; init; } = new();
    public string LogTail { get; init; } = "";
    public string? Warning { get; init; }
}

public sealed class UiPrefs
{
    public ThemePreference Theme { get; set; } = ThemePreference.Dark;
}

public sealed class ServerMonitorService : IDisposable
{
    private const string RunRegPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegName = "AuraCloudServerUI";

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private string? _adminJwt;
    private DateTimeOffset _jwtExp = DateTimeOffset.MinValue;

    public string ConfigPath { get; }
    public LocalServerConfig Config { get; private set; }

    public ServerMonitorService(string? configOverride = null)
    {
        ConfigPath = ResolveConfigPath(configOverride);
        Config = LoadConfig(ConfigPath);
    }

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, false);
        return key?.GetValue(RunRegName) is string s && !string.IsNullOrWhiteSpace(s);
    }

    public static void SetStartupEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegPath, true)
            ?? Registry.CurrentUser.CreateSubKey(RunRegPath, true);
        if (enabled)
        {
            var exe = Environment.ProcessPath ?? AppContext.BaseDirectory;
            key.SetValue(RunRegName, $"\"{exe}\" --minimized");
        }
        else
        {
            key.DeleteValue(RunRegName, false);
        }
    }

    public static UiPrefs LoadUiPrefs()
    {
        var path = GetUiPrefsPath();
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<UiPrefs>(File.ReadAllText(path)) ?? new UiPrefs();
        }
        catch { }
        return new UiPrefs();
    }

    public static void SaveUiPrefs(UiPrefs prefs)
    {
        var path = GetUiPrefsPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(prefs, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static string GetUiPrefsPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraCloudServerUI", "prefs.json");

    private static string ResolveConfigPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
            return Path.GetFullPath(explicitPath);

        var env = Environment.GetEnvironmentVariable("AURACLOUD_SERVER_CONFIG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return Path.GetFullPath(env);

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "server.json"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "server.json")),
            @"C:\AuraCloud\server.json"
        };
        return candidates.FirstOrDefault(File.Exists) ?? candidates[0];
    }

    public void ReloadConfig() => Config = LoadConfig(ConfigPath);

    private static LocalServerConfig LoadConfig(string path)
    {
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<LocalServerConfig>(File.ReadAllText(path, Encoding.UTF8)) ?? new LocalServerConfig();
        }
        catch { }
        return new LocalServerConfig();
    }

    public async Task<MonitorSnapshot> CollectAsync(CancellationToken ct = default)
    {
        ReloadConfig();
        string? warning = null;
        var (services, caddyRunning, diskTotal, diskFree, logTail) = await Task.Run(() =>
        {
            var svcList = new List<ServiceStateItem>
            {
                InspectService(Config.ServiceName, "Веб-портал AuraCloud (сайт и API)"),
                InspectService("SFTPGo", "Ядро хранения файлов (SFTPGo)")
            };
            var caddyUp = Process.GetProcessesByName("caddy").Length > 0;
            var caddyCanCtrl = caddyUp || !string.IsNullOrWhiteSpace(Config.CaddyExe) || !string.IsNullOrWhiteSpace(Config.CaddyTaskName);
            svcList.Add(new ServiceStateItem("caddy", "HTTPS-шлюз и SSL-сертификаты (Caddy)", caddyUp ? "Работает" : "Не запущен", caddyUp, caddyCanCtrl));

            long dt = 0, df = 0;
            try
            {
                var root = Path.GetPathRoot(Path.GetFullPath(Config.StorageRoot));
                if (!string.IsNullOrEmpty(root))
                {
                    var di = new DriveInfo(root);
                    if (di.IsReady) { dt = di.TotalSize; df = di.AvailableFreeSpace; }
                }
            }
            catch { }

            return (svcList, caddyUp, dt, df, ReadSftpGoLogTail());
        }, ct);

        bool portalHealthy = false;
        string serverVersion = "—";
        try
        {
            using var resp = await _http.GetAsync($"{GetLocalBaseUrl()}/healthz", ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                portalHealthy = true;
                if (doc.RootElement.TryGetProperty("version", out var v))
                    serverVersion = v.GetString() ?? "—";
            }
        }
        catch { }

        bool sftpGoHealthy = services.Any(s => s.Name == "SFTPGo" && s.IsRunning);

        var conns = new List<ActiveConnItem>();
        var bans = new List<DefenderBanItem>();
        var users = new List<ServerUserItem>();
        var shares = new List<ShareLinkItem>();

        if (!string.IsNullOrWhiteSpace(Config.SftpGoAdminUsername) && !string.IsNullOrWhiteSpace(Config.SftpGoAdminPassword))
        {
            try
            {
                var jwt = await GetSftpGoJwtAsync(ct);
                conns = await FetchConnectionsAsync(jwt, ct);
                bans = await FetchBansAsync(jwt, ct);
                users = await FetchUsersAsync(jwt, ct);
                shares = await FetchSharesAsync(jwt, ct);
                sftpGoHealthy = true;
            }
            catch (Exception ex)
            {
                warning = $"SFTPGo API: {ex.Message}";
            }
        }
        else
        {
            warning = File.Exists(ConfigPath)
                ? "В server.json не задан сервисный админ SFTPGo."
                : $"Не найден файл конфигурации {ConfigPath}";
        }

        return new MonitorSnapshot
        {
            PortalHealthy = portalHealthy,
            SftpGoHealthy = sftpGoHealthy,
            CaddyRunning = caddyRunning,
            ServerVersion = serverVersion,
            LanHost = ResolveLanHost(),
            Services = services,
            DiskTotalBytes = diskTotal,
            DiskFreeBytes = diskFree,
            Connections = conns,
            DefenderBans = bans,
            Users = users,
            Shares = shares,
            LogTail = logTail,
            Warning = warning
        };
    }

    public async Task ControlServiceAsync(string serviceName, string action)
    {
        if (string.Equals(serviceName, "caddy", StringComparison.OrdinalIgnoreCase))
        {
            await ControlCaddyAsync(action);
            return;
        }

        await Task.Run(() =>
        {
            using var sc = new ServiceController(serviceName);
            switch (action)
            {
                case "start":
                    if (sc.Status != ServiceControllerStatus.Running)
                    {
                        sc.Start();
                        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    }
                    break;
                case "stop":
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                    }
                    break;
                case "restart":
                    if (sc.Status != ServiceControllerStatus.Stopped)
                    {
                        sc.Stop();
                        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                    }
                    sc.Start();
                    sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
                    break;
            }
        });
    }

    private async Task ControlCaddyAsync(string action)
    {
        await Task.Run(() =>
        {
            var caddyExe = ResolveCaddyExe();
            var caddyCfg = ResolveCaddyConfig(caddyExe);
            var taskName = Config.CaddyTaskName;

            if (action == "stop" || action == "restart")
            {
                if (!string.IsNullOrWhiteSpace(taskName))
                {
                    RunHidden("schtasks.exe", $"/end /tn \"{taskName}\"");
                }
                foreach (var p in Process.GetProcessesByName("caddy"))
                {
                    try { p.Kill(entireProcessTree: true); p.WaitForExit(3000); } catch { }
                    finally { p.Dispose(); }
                }
            }

            if (action == "start" || action == "restart")
            {
                if (!string.IsNullOrWhiteSpace(taskName))
                {
                    RunHidden("schtasks.exe", $"/run /tn \"{taskName}\"");
                    Thread.Sleep(700);
                    if (Process.GetProcessesByName("caddy").Length > 0) return;
                }

                if (string.IsNullOrWhiteSpace(caddyExe) || !File.Exists(caddyExe))
                    throw new InvalidOperationException("Не указан путь к caddy.exe в server.json (caddyExe).");
                var args = !string.IsNullOrWhiteSpace(caddyCfg) && File.Exists(caddyCfg)
                    ? $"run --config \"{caddyCfg}\""
                    : "run";
                Process.Start(new ProcessStartInfo
                {
                    FileName = caddyExe,
                    Arguments = args,
                    WorkingDirectory = Path.GetDirectoryName(caddyExe) ?? AppContext.BaseDirectory,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
            }
        });
    }

    private string? ResolveCaddyExe()
    {
        if (!string.IsNullOrWhiteSpace(Config.CaddyExe) && File.Exists(Config.CaddyExe))
            return Config.CaddyExe;
        try
        {
            var p = Process.GetProcessesByName("caddy").FirstOrDefault();
            return p?.MainModule?.FileName;
        }
        catch { return null; }
    }

    private string? ResolveCaddyConfig(string? caddyExe)
    {
        if (!string.IsNullOrWhiteSpace(Config.CaddyConfig) && File.Exists(Config.CaddyConfig))
            return Config.CaddyConfig;
        if (!string.IsNullOrWhiteSpace(caddyExe))
        {
            var sibling = Path.Combine(Path.GetDirectoryName(caddyExe) ?? "", "Caddyfile");
            if (File.Exists(sibling)) return sibling;
        }
        return null;
    }

    private static void RunHidden(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true
            });
            p?.WaitForExit(5000);
        }
        catch { }
    }

    public string? ResolveLanHost()
    {
        if (!string.IsNullOrWhiteSpace(Config.LocalLanHost))
            return Config.LocalLanHost.Trim();
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                    or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel
                    or System.Net.NetworkInformation.NetworkInterfaceType.Ppp) continue;
                var name = ni.Name + " " + ni.Description;
                if (name.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("HomeProxy", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                    var b = ua.Address.GetAddressBytes();
                    if ((b[0] == 192 && b[1] == 168) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                        return ua.Address.ToString();
                }
            }
        }
        catch { }
        return null;
    }

    public (string ConnectUrl, string ProfileJson) BuildConnectProfileForUser(string username)
    {
        var webUrl = string.IsNullOrWhiteSpace(Config.PublicWebUrl) ? Config.ListenUrl : Config.PublicWebUrl.TrimEnd('/');
        var webDav = string.IsNullOrWhiteSpace(Config.PublicWebDavUrl) ? webUrl : Config.PublicWebDavUrl.TrimEnd('/');
        var sftpHost = string.IsNullOrWhiteSpace(Config.PublicSftpHost) ? new Uri(webUrl).Host : Config.PublicSftpHost;
        var sftpPort = Config.PublicSftpPort > 0 ? Config.PublicSftpPort : 2022;
        var lanHost = ResolveLanHost();
        var listenUri = new Uri(Config.ListenUrl);
        var lanWebUrl = string.IsNullOrWhiteSpace(lanHost) ? null : $"http://{lanHost}:{listenUri.Port}";

        var connectUrl = $"auracloud://connect?name={Uri.EscapeDataString("AuraCloud")}" +
                         $"&web={Uri.EscapeDataString(webUrl)}" +
                         $"&webdav={Uri.EscapeDataString(webDav)}" +
                         $"&sftp={Uri.EscapeDataString(sftpHost)}" +
                         $"&port={sftpPort}" +
                         $"&user={Uri.EscapeDataString(username)}" +
                         (string.IsNullOrWhiteSpace(lanHost) ? "" : $"&lan={Uri.EscapeDataString(lanHost)}&lanweb={Uri.EscapeDataString(lanWebUrl!)}");

        var json = JsonSerializer.Serialize(new
        {
            format = "auracloud-profile-v1",
            name = "AuraCloud",
            webUrl,
            webDavUrl = webDav,
            sftpHost,
            sftpPort,
            lanHost,
            lanWebUrl,
            username
        }, new JsonSerializerOptions { WriteIndented = true });

        return (connectUrl, json);
    }

    public async Task UnbanIpAsync(string idOrIp, CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        var targetId = idOrIp.Trim();
        if (targetId.Contains('.') || targetId.Contains(':'))
        {
            var bans = await FetchBansAsync(jwt, ct);
            targetId = bans.FirstOrDefault(b => string.Equals(b.Ip, targetId, StringComparison.OrdinalIgnoreCase))?.Id
                ?? Convert.ToHexString(Encoding.ASCII.GetBytes(targetId)).ToLowerInvariant();
        }
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/defender/hosts/{Uri.EscapeDataString(targetId)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            _adminJwt = null;
        resp.EnsureSuccessStatusCode();
    }

    public async Task CreateUserAsync(
        string username,
        string password,
        string? homeDir,
        long quotaGb,
        string preset,
        bool isPortalAdmin,
        string? description,
        CancellationToken ct = default)
    {
        var uname = username.Trim();
        if (string.IsNullOrWhiteSpace(uname) || string.IsNullOrEmpty(password))
            throw new InvalidOperationException("Укажите логин и пароль.");

        var resolvedHome = string.IsNullOrWhiteSpace(homeDir)
            ? Path.Combine(Config.StorageRoot, uname)
            : homeDir.Trim();
        Directory.CreateDirectory(resolvedHome);

        var perms = PermissionsFromPreset(preset);
        var quotaBytes = quotaGb > 0 ? quotaGb * 1024L * 1024L * 1024L : 0L;
        var payload = new
        {
            username = uname,
            password,
            status = 1,
            home_dir = resolvedHome,
            quota_size = quotaBytes,
            description = description ?? "",
            permissions = new Dictionary<string, List<string>> { ["/"] = perms }
        };

        var jwt = await GetSftpGoJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/users");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await resp.Content.ReadAsStringAsync(ct));

        if (isPortalAdmin && !Config.AdminUsers.Any(u => string.Equals(u, uname, StringComparison.OrdinalIgnoreCase)))
        {
            Config.AdminUsers.Add(uname);
            SavePortalConfig();
        }
    }

    public async Task UpdateUserAsync(
        string username,
        string? newUsername,
        int status,
        string? newPassword,
        string? homeDir,
        long quotaGb,
        string preset,
        bool isPortalAdmin,
        string? description,
        CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        var baseUrl = Config.SftpGoApiUrl.TrimEnd('/');
        var targetUsername = username;

        var requestedNew = newUsername?.Trim();
        if (!string.IsNullOrWhiteSpace(requestedNew) && !string.Equals(requestedNew, username, StringComparison.Ordinal))
        {
            await RenameUserPreservingPasswordAsync(jwt, baseUrl, username, requestedNew, ct);
            if (Config.AdminUsers.RemoveAll(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Config.AdminUsers.Add(requestedNew);
                SavePortalConfig();
            }
            targetUsername = requestedNew;
        }

        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(targetUsername)}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var getResp = await _http.SendAsync(getReq, ct);
        getResp.EnsureSuccessStatusCode();

        var existingJson = await getResp.Content.ReadAsStringAsync(ct);
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(existingJson) ?? new();

        var resolvedHome = string.IsNullOrWhiteSpace(homeDir)
            ? Path.Combine(Config.StorageRoot, targetUsername)
            : homeDir.Trim();
        Directory.CreateDirectory(resolvedHome);

        dict["username"] = targetUsername;
        dict["status"] = status == 0 ? 0 : 1;
        dict["home_dir"] = resolvedHome;
        dict["quota_size"] = quotaGb > 0 ? quotaGb * 1024L * 1024L * 1024L : 0L;
        dict["description"] = description ?? "";
        dict["permissions"] = new Dictionary<string, List<string>> { ["/"] = PermissionsFromPreset(preset) };
        if (!string.IsNullOrEmpty(newPassword))
            dict["password"] = newPassword;

        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(targetUsername)}");
        putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        putReq.Content = new StringContent(JsonSerializer.Serialize(dict), Encoding.UTF8, "application/json");
        using var putResp = await _http.SendAsync(putReq, ct);
        if (!putResp.IsSuccessStatusCode)
            throw new InvalidOperationException(await putResp.Content.ReadAsStringAsync(ct));

        if (isPortalAdmin && !Config.AdminUsers.Any(u => string.Equals(u, targetUsername, StringComparison.OrdinalIgnoreCase)))
        {
            Config.AdminUsers.Add(targetUsername);
            SavePortalConfig();
        }
        else if (!isPortalAdmin && Config.AdminUsers.RemoveAll(u => string.Equals(u, targetUsername, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            SavePortalConfig();
        }
    }

    private async Task RenameUserPreservingPasswordAsync(string jwt, string baseUrl, string oldUsername, string newUsername, CancellationToken ct)
    {
        using var checkReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(newUsername)}");
        checkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var checkResp = await _http.SendAsync(checkReq, ct);
        if (checkResp.IsSuccessStatusCode && !string.Equals(oldUsername, newUsername, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Пользователь «{newUsername}» уже существует.");

        using var dumpReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/dumpdata?output-data=1");
        dumpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var dumpResp = await _http.SendAsync(dumpReq, ct);
        dumpResp.EnsureSuccessStatusCode();

        using var dumpDoc = JsonDocument.Parse(await dumpResp.Content.ReadAsStringAsync(ct));
        Dictionary<string, JsonElement>? target = null;
        if (dumpDoc.RootElement.TryGetProperty("users", out var usersArr) && usersArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in usersArr.EnumerateArray())
            {
                if (item.TryGetProperty("username", out var un) &&
                    string.Equals(un.GetString(), oldUsername, StringComparison.OrdinalIgnoreCase))
                {
                    target = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(item.GetRawText());
                    break;
                }
            }
        }
        if (target is null) throw new InvalidOperationException("Исходный пользователь не найден.");

        target.Remove("id");
        using var nameDoc = JsonDocument.Parse(JsonSerializer.Serialize(newUsername));
        target["username"] = nameDoc.RootElement.Clone();

        using var loadReq = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/v2/loaddata?mode=1");
        loadReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        loadReq.Content = new StringContent(JsonSerializer.Serialize(new { users = new[] { target } }), Encoding.UTF8, "application/json");
        using var loadResp = await _http.SendAsync(loadReq, ct);
        if (!loadResp.IsSuccessStatusCode)
            throw new InvalidOperationException(await loadResp.Content.ReadAsStringAsync(ct));

        using var delReq = new HttpRequestMessage(HttpMethod.Delete, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(oldUsername)}");
        delReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var delResp = await _http.SendAsync(delReq, ct);
        delResp.EnsureSuccessStatusCode();
    }

    public async Task DeleteUserAsync(string username, CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/users/{Uri.EscapeDataString(username)}");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await resp.Content.ReadAsStringAsync(ct));

        if (Config.AdminUsers.RemoveAll(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase)) > 0)
            SavePortalConfig();
    }

    private void SavePortalConfig()
    {
        if (!File.Exists(ConfigPath)) return;
        var root = JsonSerializer.Deserialize<Dictionary<string, object?>>(File.ReadAllText(ConfigPath, Encoding.UTF8)) ?? new();
        root["adminUsers"] = Config.AdminUsers;
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
    }

    private static List<string> PermissionsFromPreset(string preset) => preset.ToLowerInvariant() switch
    {
        "readonly" => new() { "list", "download" },
        "readwrite" => new() { "list", "download", "upload", "overwrite", "create_dirs", "rename", "copy" },
        _ => new() { "*" }
    };

    public async Task ToggleUserStatusAsync(string username, int currentStatus, CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        var baseUrl = Config.SftpGoApiUrl.TrimEnd('/');
        using var getReq = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(username)}");
        getReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var getResp = await _http.SendAsync(getReq, ct);
        getResp.EnsureSuccessStatusCode();

        var dict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(await getResp.Content.ReadAsStringAsync(ct))!;
        var newStatus = currentStatus == 1 ? 0 : 1;
        using var statusDoc = JsonDocument.Parse(newStatus.ToString());
        dict["status"] = statusDoc.RootElement.Clone();

        using var putReq = new HttpRequestMessage(HttpMethod.Put, $"{baseUrl}/api/v2/users/{Uri.EscapeDataString(username)}");
        putReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        putReq.Content = new StringContent(JsonSerializer.Serialize(dict), Encoding.UTF8, "application/json");
        using var putResp = await _http.SendAsync(putReq, ct);
        putResp.EnsureSuccessStatusCode();
    }

    public async Task<(bool UpdateAvailable, string Message, bool CanApply)> CheckServerUpdateAsync(string curVersion, CancellationToken ct = default)
    {
        var pemCandidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "release-public.pem"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "release-public.pem"))
        };
        var pemPath = pemCandidates.FirstOrDefault(File.Exists);
        if (pemPath is null)
            return (false, "Отсутствует release-public.pem рядом с сервером.", false);

        var feed = $"https://github.com/{Config.GithubRepo}/releases/latest/download";
        var manifest = await _http.GetByteArrayAsync($"{feed}/release.json", ct);
        var sig = await _http.GetByteArrayAsync($"{feed}/release.sig", ct);
        var pubPem = await File.ReadAllTextAsync(pemPath, ct);

        if (!VerifyEd25519(manifest, sig, pubPem))
            return (false, "Ошибка: подпись Ed25519 не прошла проверку.", false);

        using var doc = JsonDocument.Parse(manifest);
        if (!doc.RootElement.TryGetProperty("artifacts", out var arr))
            return (false, "Пустой манифест release.json.", false);

        var curClean = Version.TryParse(curVersion.TrimStart('v'), out var cv) ? cv : new Version(1, 0, 0);
        foreach (var el in arr.EnumerateArray())
        {
            if (el.GetProperty("component").GetString() != "server") continue;
            if (el.GetProperty("platform").GetString() != "windows") continue;
            if (el.GetProperty("channel").GetString() != Config.UpdateChannel) continue;
            var latestStr = el.GetProperty("version").GetString() ?? "1.0.0";
            if (Version.TryParse(latestStr.TrimStart('v'), out var lv) && lv > curClean)
            {
                return (true, $"Доступно обновление сервера v{latestStr} (Ed25519 подтверждена).", true);
            }
        }
        return (false, $"Установлена актуальная версия v{curClean.ToString(3)} (Ed25519 подтверждена).", false);
    }

    public (bool Started, string Message) TriggerServerUpdate()
    {
        var serverDir = Path.GetDirectoryName(ConfigPath) ?? AppContext.BaseDirectory;
        var toolPath = Path.Combine(serverDir, "AuraCloud.ReleaseTool.exe");
        var pubPath = Path.Combine(serverDir, "release-public.pem");
        if (!File.Exists(toolPath) || !File.Exists(pubPath))
            return (false, $"Не найден AuraCloud.ReleaseTool.exe в {serverDir}");

        var tempDir = Path.Combine(Path.GetTempPath(), "auracloud-server-updater");
        Directory.CreateDirectory(tempDir);
        var tempTool = Path.Combine(tempDir, "AuraCloud.ReleaseTool.exe");
        var tempPem = Path.Combine(tempDir, "release-public.pem");
        File.Copy(toolPath, tempTool, true);
        File.Copy(pubPath, tempPem, true);

        var feed = $"https://github.com/{Config.GithubRepo}/releases/latest/download";
        var args = $"apply-server --manifest \"{feed}/release.json\" --sig \"{feed}/release.sig\" --public-key \"{tempPem}\" --service \"{Config.ServiceName}\" --install-dir \"{serverDir.TrimEnd('\\')}\" --channel \"{Config.UpdateChannel}\" --health-url \"{GetLocalBaseUrl()}/healthz\"";

        Process.Start(new ProcessStartInfo
        {
            FileName = tempTool,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = tempDir
        });
        return (true, "Запущено обновление службы сервера. Статус обновится автоматически.");
    }

    private string GetLocalBaseUrl()
    {
        var url = Config.ListenUrl.TrimEnd('/');
        return url.Replace("://0.0.0.0:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                  .Replace("://*:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase)
                  .Replace("://+:", "://127.0.0.1:", StringComparison.OrdinalIgnoreCase);
    }

    private static ServiceStateItem InspectService(string name, string display)
    {
        try
        {
            using var sc = new ServiceController(name);
            var st = sc.Status;
            var label = st switch
            {
                ServiceControllerStatus.Running => "Работает",
                ServiceControllerStatus.Stopped => "Остановлена",
                ServiceControllerStatus.StartPending => "Запускается",
                ServiceControllerStatus.StopPending => "Останавливается",
                _ => st.ToString()
            };
            return new ServiceStateItem(name, display, label, st == ServiceControllerStatus.Running, true);
        }
        catch
        {
            return new ServiceStateItem(name, display, "Не установлена", false, false);
        }
    }

    private async Task<string> GetSftpGoJwtAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_adminJwt) && DateTimeOffset.UtcNow < _jwtExp)
            return _adminJwt;

        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{Config.SftpGoAdminUsername}:{Config.SftpGoAdminPassword}"));
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/token");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", basic);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            _adminJwt = null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        _adminJwt = doc.RootElement.GetProperty("access_token").GetString() ?? "";
        _jwtExp = DateTimeOffset.UtcNow.AddMinutes(8);
        return _adminJwt;
    }

    private async Task<List<ActiveConnItem>> FetchConnectionsAsync(string jwt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/connections");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            _adminJwt = null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<ActiveConnItem>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in doc.RootElement.EnumerateArray())
            {
                var u = c.TryGetProperty("username", out var up) ? up.GetString() ?? "—" : "—";
                var proto = c.TryGetProperty("protocol", out var pp) ? pp.GetString() ?? "—" : "—";
                var addr = c.TryGetProperty("remote_addr", out var ap) ? ap.GetString() ?? "—" : "—";
                var ms = c.TryGetProperty("connection_time", out var ctProp) && ctProp.TryGetInt64(out var t) ? t : 0;
                var dur = ms > 0
                    ? (DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeMilliseconds(ms)).ToString(@"hh\:mm\:ss")
                    : "—";
                list.Add(new ActiveConnItem(u, proto, addr, dur));
            }
        }
        return list;
    }

    private async Task<List<DefenderBanItem>> FetchBansAsync(string jwt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/defender/hosts");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return new();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<DefenderBanItem>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in doc.RootElement.EnumerateArray())
            {
                if (!b.TryGetProperty("ban_time", out var bt) || bt.ValueKind != JsonValueKind.String ||
                    !DateTimeOffset.TryParse(bt.GetString(), out var banUntil) || banUntil <= DateTimeOffset.UtcNow)
                    continue;
                var id = b.TryGetProperty("id", out var idP) ? idP.GetString() : null;
                var ip = b.TryGetProperty("ip", out var ipP) ? ipP.GetString() : id;
                var sc = b.TryGetProperty("score", out var sP) && sP.TryGetInt32(out var sv) ? sv : 0;
                if (!string.IsNullOrEmpty(ip)) list.Add(new DefenderBanItem(id ?? ip, ip, sc));
            }
        }
        return list;
    }

    private async Task<List<ServerUserItem>> FetchUsersAsync(string jwt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/users?limit=500");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            _adminJwt = null;
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<ServerUserItem>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in doc.RootElement.EnumerateArray())
            {
                var uname = u.GetProperty("username").GetString() ?? "";
                var status = u.TryGetProperty("status", out var st) ? st.GetInt32() : 1;
                var home = u.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? "" : "";
                var qs = u.TryGetProperty("quota_size", out var q) ? q.GetInt64() : 0;
                var uqs = u.TryGetProperty("used_quota_size", out var uq) ? uq.GetInt64() : 0;
                var perms = new List<string>();
                if (u.TryGetProperty("permissions", out var po) && po.TryGetProperty("/", out var pa) && pa.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pa.EnumerateArray())
                        if (p.GetString() is string ps) perms.Add(ps);
                }
                var permLabel = perms.Contains("*") ? "Полный доступ" : perms.Contains("upload") ? "Чтение и запись" : "Только чтение";
                var preset = perms.Contains("*") ? "full" : perms.Contains("upload") ? "readwrite" : "readonly";
                var quotaGb = qs > 0 ? qs / (1024L * 1024L * 1024L) : 0L;
                var quotaLabel = qs > 0 ? $"{FormatBytes(uqs)} / {quotaGb} ГБ" : $"{FormatBytes(uqs)} / Без лимита";
                var desc = u.TryGetProperty("description", out var ds) ? ds.GetString() : null;
                var isAdmin = Config.AdminUsers.Any(a => string.Equals(a, uname, StringComparison.OrdinalIgnoreCase));
                list.Add(new ServerUserItem(uname, status, home, permLabel, preset, quotaGb, quotaLabel, isAdmin, desc));
            }
        }
        return list;
    }

    public string ResolveSafeStoragePath(string? relativePath)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(Config.StorageRoot) ? @"D:\Storage" : Config.StorageRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var rel = (relativePath ?? "/").Replace('\\', '/').Trim();
        if (string.IsNullOrEmpty(rel) || rel == "/")
            return root;

        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg is "." or "..")
                throw new UnauthorizedAccessException("Недопустимый путь.");
        }

        var combined = Path.GetFullPath(Path.Combine(new[] { root }.Concat(segments).ToArray()));
        if (!string.Equals(combined, root, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Выход за пределы корня хранилища запрещён.");
        }
        return combined;
    }

    public (string NormalizedRel, List<StorageEntryItem> Entries) ListStorageEntries(string? relativePath)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(Config.StorageRoot) ? @"D:\Storage" : Config.StorageRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = ResolveSafeStoragePath(relativePath);
        if (!Directory.Exists(target))
            return ("/", new List<StorageEntryItem>());

        var normRel = string.Equals(target, root, StringComparison.OrdinalIgnoreCase)
            ? "/"
            : "/" + Path.GetRelativePath(root, target).Replace('\\', '/').TrimStart('/');

        var di = new DirectoryInfo(target);
        var dirs = di.GetDirectories()
            .OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .Select(d =>
            {
                var vpath = "/" + Path.GetRelativePath(root, d.FullName).Replace('\\', '/').TrimStart('/');
                return new StorageEntryItem(d.Name, true, "Папка", 0, "—", d.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), d.FullName, vpath);
            });

        var files = di.GetFiles()
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .Select(f =>
            {
                var vpath = "/" + Path.GetRelativePath(root, f.FullName).Replace('\\', '/').TrimStart('/');
                return new StorageEntryItem(f.Name, false, "Файл", f.Length, FormatBytes(f.Length), f.LastWriteTime.ToString("dd.MM.yyyy HH:mm"), f.FullName, vpath);
            });

        return (normRel, dirs.Concat(files).ToList());
    }

    public void CreateStorageFolder(string? relativeParent, string folderName)
    {
        var clean = folderName.Trim();
        if (string.IsNullOrWhiteSpace(clean) || clean.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("Недопустимое имя папки.");
        var parent = ResolveSafeStoragePath(relativeParent);
        Directory.CreateDirectory(Path.Combine(parent, clean));
    }

    public void CopyFilesToStorage(string? relativeParent, IEnumerable<string> sourceFiles)
    {
        var parent = ResolveSafeStoragePath(relativeParent);
        Directory.CreateDirectory(parent);
        foreach (var src in sourceFiles)
        {
            if (!File.Exists(src)) continue;
            var dest = Path.Combine(parent, Path.GetFileName(src));
            File.Copy(src, dest, overwrite: true);
        }
    }

    public void DeleteStorageEntry(string fullPath)
    {
        var root = Path.GetFullPath(string.IsNullOrWhiteSpace(Config.StorageRoot) ? @"D:\Storage" : Config.StorageRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(fullPath);
        if (string.Equals(target, root, StringComparison.OrdinalIgnoreCase) ||
            !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException("Нельзя удалить корень хранилища.");
        }

        if (Directory.Exists(target)) Directory.Delete(target, recursive: true);
        else if (File.Exists(target)) File.Delete(target);
    }

    public async Task CreateShareAsync(string username, string name, string virtualPath, int hoursValid, bool allowWrite, CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        var id = Guid.NewGuid().ToString("N")[..22];
        var vpath = "/" + (virtualPath ?? "/").Replace('\\', '/').TrimStart('/');
        long expiresAt = hoursValid > 0 ? DateTimeOffset.UtcNow.AddHours(hoursValid).ToUnixTimeMilliseconds() : 0;
        var payload = new
        {
            shares = new[]
            {
                new
                {
                    id,
                    name = string.IsNullOrWhiteSpace(name) ? Path.GetFileName(vpath.TrimEnd('/')) is { Length: > 0 } n ? n : "Общая папка" : name.Trim(),
                    scope = allowWrite ? 3 : 1,
                    paths = new[] { vpath },
                    username,
                    expires_at = expiresAt
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/loaddata?mode=1");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await resp.Content.ReadAsStringAsync(ct));
    }

    public async Task ExpireShareAsync(ShareLinkItem share, CancellationToken ct = default)
    {
        var jwt = await GetSftpGoJwtAsync(ct);
        var payload = new
        {
            shares = new[]
            {
                new
                {
                    id = share.Id,
                    name = share.Name,
                    scope = share.Scope,
                    paths = share.Paths,
                    username = share.Username,
                    expires_at = 1L
                }
            }
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/loaddata?mode=2");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await resp.Content.ReadAsStringAsync(ct));
    }

    private async Task<List<ShareLinkItem>> FetchSharesAsync(string jwt, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{Config.SftpGoApiUrl.TrimEnd('/')}/api/v2/dumpdata?output-data=1");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        using var resp = await _http.SendAsync(req, ct);
        if (!resp.IsSuccessStatusCode) return new();

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<ShareLinkItem>();
        var baseUrl = string.IsNullOrWhiteSpace(Config.PublicWebUrl) ? Config.ListenUrl.TrimEnd('/') : Config.PublicWebUrl.TrimEnd('/');
        var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        if (doc.RootElement.TryGetProperty("shares", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in arr.EnumerateArray())
            {
                var id = s.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                if (string.IsNullOrEmpty(id)) continue;
                var name = s.TryGetProperty("name", out var nP) ? nP.GetString() ?? id : id;
                var uname = s.TryGetProperty("username", out var uP) ? uP.GetString() ?? "—" : "—";
                var scope = s.TryGetProperty("scope", out var scP) && scP.TryGetInt32(out var scV) ? scV : 1;
                var exp = s.TryGetProperty("expires_at", out var exP) && exP.TryGetInt64(out var exV) ? exV : 0L;
                var used = s.TryGetProperty("tokens_counter", out var tcP) && tcP.TryGetInt32(out var tcV) ? tcV : 0;
                var maxT = s.TryGetProperty("max_tokens", out var mtP) && mtP.TryGetInt32(out var mtV) ? mtV : 0;

                var paths = new List<string>();
                if (s.TryGetProperty("paths", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in pArr.EnumerateArray())
                        if (p.GetString() is string ps) paths.Add(ps);
                }

                var isActive = exp == 0 || exp > nowMs;
                var expLabel = exp == 0 ? "Бессрочно" : (exp <= 1 ? "Отозвана" : (exp <= nowMs ? "Истекла" : DateTimeOffset.FromUnixTimeMilliseconds(exp).ToLocalTime().ToString("dd.MM.yyyy HH:mm")));
                var scopeLabel = (scope & 2) != 0 ? "Чтение и загрузка" : "Только чтение";
                var shareUrl = $"{baseUrl}/web/share/{id}";
                var pathsLabel = paths.Count > 0 ? string.Join(", ", paths) : "/";

                list.Add(new ShareLinkItem(id, name, uname, scope, scopeLabel, paths, pathsLabel, exp, expLabel, used, maxT, shareUrl, isActive));
            }
        }
        return list.Where(s => s.ExpiresAtMs != 1L).OrderByDescending(s => s.IsActive).ToList();
    }

    private static string ReadSftpGoLogTail()
    {
        var logCandidates = new[] { @"C:\SFTPGo\sftpgo.log", @"C:\AuraCloud\auracloud.log" };
        var path = logCandidates.FirstOrDefault(File.Exists);
        if (path is null) return "Лог-файл C:\\SFTPGo\\sftpgo.log не найден.";

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs, Encoding.UTF8);
            var lines = new Queue<string>(80);
            while (sr.ReadLine() is string line)
            {
                if (lines.Count >= 80) lines.Dequeue();
                lines.Enqueue(line);
            }
            return string.Join(Environment.NewLine, lines);
        }
        catch (Exception ex)
        {
            return $"Ошибка чтения лога: {ex.Message}";
        }
    }

    private static bool VerifyEd25519(byte[] payload, byte[] sigBytesFile, string publicKeyPem)
    {
        var sig = Convert.FromBase64String(Encoding.ASCII.GetString(sigBytesFile).Trim());
        using var sr = new StringReader(publicKeyPem);
        var pub = new PemReader(sr).ReadObject() as Ed25519PublicKeyParameters;
        if (pub is null) return false;
        var v = new Ed25519Signer();
        v.Init(false, pub);
        v.BlockUpdate(payload, 0, payload.Length);
        return v.VerifySignature(sig);
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 Б";
        string[] u = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double val = bytes;
        int i = 0;
        while (val >= 1024 && i < u.Length - 1) { val /= 1024; i++; }
        return $"{(val >= 10 || i == 0 ? val.ToString("0") : val.ToString("0.0"))} {u[i]}";
    }

    public void Dispose() => _http.Dispose();
}
