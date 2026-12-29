using System.IO.Compression;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraCloud.Server.Models;
using AuraCloud.Server.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Net.Codecrete.QrCodeGenerator;

var configPath = ResolveConfigPath(args);
var config = LoadOrCreateConfig(configPath);
var configLock = new SemaphoreSlim(1, 1);
var lastConfigWriteUtc = File.Exists(configPath) ? File.GetLastWriteTimeUtc(configPath) : DateTime.MinValue;

void SyncStorageRootFromDiskIfChanged()
{
    try
    {
        if (!File.Exists(configPath)) return;
        var wt = File.GetLastWriteTimeUtc(configPath);
        if (wt <= lastConfigWriteUtc) return;
        var updated = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(configPath, Encoding.UTF8));
        if (updated is not null && !string.IsNullOrWhiteSpace(updated.StorageRoot))
            config.StorageRoot = updated.StorageRoot;
        lastConfigWriteUtc = wt;
    }
    catch { }
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = config.ServiceName);

builder.WebHost.UseUrls(config.ListenUrl);
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = null; // Streaming uploads
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = long.MaxValue;
    options.ValueLengthLimit = int.MaxValue;
    options.MultipartHeadersLengthLimit = int.MaxValue;
});

builder.Services.AddSingleton(config);
builder.Services.AddSingleton<CloudDataService>();
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<SftpGoClient>();
builder.Services.AddSingleton<UpdateService>();
builder.Services.AddSingleton<ZipDownloadService>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

var app = builder.Build();

var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
if (!Directory.Exists(wwwroot))
{
    var cwdRoot = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
    if (Directory.Exists(cwdRoot))
        wwwroot = cwdRoot;
}
if (Directory.Exists(wwwroot))
{
    var fileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(wwwroot);
    app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
    app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });
}

var contentTypeProvider = new FileExtensionContentTypeProvider();

static string ResolveConfigPath(string[] args)
{
    for (int i = 0; i < args.Length - 1; i++)
    {
        if (args[i] == "--config")
            return Path.GetFullPath(args[i + 1]);
    }

    var envPath = Environment.GetEnvironmentVariable("AURACLOUD_SERVER_CONFIG");
    if (!string.IsNullOrWhiteSpace(envPath))
        return Path.GetFullPath(envPath);

    return Path.Combine(AppContext.BaseDirectory, "server.json");
}

static ServerConfig LoadOrCreateConfig(string path)
{
    ServerConfig cfg;
    if (File.Exists(path))
    {
        var json = File.ReadAllText(path, Encoding.UTF8);
        cfg = JsonSerializer.Deserialize<ServerConfig>(json) ?? new ServerConfig();
    }
    else
    {
        cfg = new ServerConfig();
    }

    bool dirty = false;
    if (string.IsNullOrWhiteSpace(cfg.SessionSecret))
    {
        cfg.SessionSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        dirty = true;
    }
    if (string.IsNullOrWhiteSpace(cfg.VaultRecoverySecret))
    {
        cfg.VaultRecoverySecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        dirty = true;
    }
    if (dirty && File.Exists(path))
    {
        try
        {
            var updated = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(path, updated, Encoding.UTF8);
        }
        catch
        {
            // Ignore if config directory is read-only
        }
    }

    return cfg;
}

async Task SaveConfigAsync(ServerConfig cfg)
{
    await configLock.WaitAsync();
    try
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(configPath, json, Encoding.UTF8);
        lastConfigWriteUtc = File.GetLastWriteTimeUtc(configPath);
    }
    finally
    {
        configLock.Release();
    }
}

string GetClientIp(HttpContext ctx)
{
    var xff = ctx.Request.Headers["X-Forwarded-For"].FirstOrDefault();
    if (!string.IsNullOrWhiteSpace(xff))
        return xff.Split(',')[0].Trim();
    return ctx.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
}

bool IsPortalAdmin(string username) =>
    config.AdminUsers.Any(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase));

UserSessionInfo BuildUserSessionInfo(string username, JsonElement user)
{
    var homeDir = user.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? config.StorageRoot : config.StorageRoot;
    var quotaSize = user.TryGetProperty("quota_size", out var qs) ? qs.GetInt64() : 0;
    var usedQuotaSize = user.TryGetProperty("used_quota_size", out var uqs) ? uqs.GetInt64() : 0;
    var desc = user.TryGetProperty("description", out var ds) ? ds.GetString() : null;

    var perms = new List<string>();
    if (user.TryGetProperty("permissions", out var pObj) && pObj.TryGetProperty("/", out var rootArr) && rootArr.ValueKind == JsonValueKind.Array)
    {
        foreach (var p in rootArr.EnumerateArray())
        {
            var s = p.GetString();
            if (!string.IsNullOrEmpty(s))
                perms.Add(s);
        }
    }

    var virtualFolders = ParseVirtualFolders(user);
    return new UserSessionInfo(
        username,
        IsPortalAdmin(username),
        homeDir,
        perms,
        quotaSize,
        usedQuotaSize,
        desc,
        virtualFolders);
}

static List<VirtualFolderDto> ParseVirtualFolders(JsonElement user)
{
    var list = new List<VirtualFolderDto>();
    if (!user.TryGetProperty("virtual_folders", out var vfArr) || vfArr.ValueKind != JsonValueKind.Array)
        return list;

    foreach (var vf in vfArr.EnumerateArray())
    {
        var vpath = vf.TryGetProperty("virtual_path", out var vp) ? vp.GetString() : null;
        var mpath = vf.TryGetProperty("mapped_path", out var mp) ? mp.GetString() : null;
        var name = vf.TryGetProperty("name", out var np) ? np.GetString() : null;
        if (!string.IsNullOrWhiteSpace(vpath) && !string.IsNullOrWhiteSpace(mpath))
        {
            var normV = "/" + vpath.Replace('\\', '/').Trim().Trim('/');
            if (normV != "/")
                list.Add(new VirtualFolderDto(normV, mpath, name));
        }
    }
    return list;
}

async Task<(SessionData? Session, UserSessionInfo? User)> RequireUserAsync(HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct)
{
    var sessionSvc = ctx.RequestServices.GetRequiredService<SessionService>();
    SessionData? session = sessionSvc.ValidateBearer(ctx.Request.Headers.Authorization.ToString());
    if (session is null && ctx.Request.Cookies.TryGetValue(SessionService.CookieName, out var cookie))
        session = sessionSvc.ValidateCookie(cookie);

    if (session is null)
        return (null, null);

    var userEl = await sftpGo.GetUserByAdminAsync(session.Username, ct);
    if (userEl is null)
        return (null, null);

    var user = userEl.Value;
    if (user.TryGetProperty("status", out var st) && st.GetInt32() != 1)
        return (null, null);

    return (session, BuildUserSessionInfo(session.Username, user));
}

static bool HasPermission(UserSessionInfo user, string required)
{
    if (user.RootPermissions.Contains("*", StringComparer.OrdinalIgnoreCase))
        return true;
    return user.RootPermissions.Contains(required, StringComparer.OrdinalIgnoreCase);
}

static string NormalizeVirtualPath(string? virtualPath)
{
    var rel = (virtualPath ?? "/").Replace('\\', '/').Trim();
    if (string.IsNullOrEmpty(rel) || rel == "/")
        return "/";
    var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
    foreach (var seg in segments)
    {
        if (seg is "." or "..")
            throw new UnauthorizedAccessException("Недопустимый путь.");
    }
    return "/" + string.Join('/', segments);
}

static bool IsMountRoot(UserSessionInfo user, string? virtualPath)
{
    var norm = NormalizeVirtualPath(virtualPath);
    if (norm == "/") return true;
    return user.VirtualFolders.Any(vf => string.Equals(vf.VirtualPath, norm, StringComparison.OrdinalIgnoreCase));
}

static string ResolveUserPath(UserSessionInfo user, string? virtualPath)
{
    var norm = NormalizeVirtualPath(virtualPath);
    var basePhysical = user.HomeDir;
    var subPath = norm.TrimStart('/');

    var matchedVf = user.VirtualFolders
        .OrderByDescending(vf => vf.VirtualPath.Length)
        .FirstOrDefault(vf =>
            string.Equals(norm, vf.VirtualPath, StringComparison.OrdinalIgnoreCase) ||
            norm.StartsWith(vf.VirtualPath + "/", StringComparison.OrdinalIgnoreCase));

    if (matchedVf is not null)
    {
        basePhysical = matchedVf.MappedPath;
        subPath = norm.Length > matchedVf.VirtualPath.Length
            ? norm[(matchedVf.VirtualPath.Length + 1)..]
            : string.Empty;
    }

    var fullBase = Path.GetFullPath(basePhysical);
    var rootAnchor = Path.GetPathRoot(fullBase);
    var trimmedBase = string.Equals(fullBase, rootAnchor, StringComparison.OrdinalIgnoreCase)
        ? fullBase
        : fullBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    if (string.IsNullOrEmpty(subPath))
        return trimmedBase;

    var segments = subPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
    var combined = Path.GetFullPath(Path.Combine(new[] { trimmedBase }.Concat(segments).ToArray()));
    var prefixCheck = trimmedBase.EndsWith(Path.DirectorySeparatorChar) ? trimmedBase : trimmedBase + Path.DirectorySeparatorChar;
    if (!string.Equals(combined, trimmedBase, StringComparison.OrdinalIgnoreCase) &&
        !combined.StartsWith(prefixCheck, StringComparison.OrdinalIgnoreCase))
    {
        throw new UnauthorizedAccessException("Выход за пределы доступного каталога запрещён.");
    }

    return combined;
}

static string ToVirtualPath(UserSessionInfo user, string fullPath)
{
    var target = Path.GetFullPath(fullPath);

    foreach (var vf in user.VirtualFolders.OrderByDescending(v => v.MappedPath.Length))
    {
        var vfBase = Path.GetFullPath(vf.MappedPath);
        var vfAnchor = Path.GetPathRoot(vfBase);
        var vfTrimmed = string.Equals(vfBase, vfAnchor, StringComparison.OrdinalIgnoreCase)
            ? vfBase
            : vfBase.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var vfPrefix = vfTrimmed.EndsWith(Path.DirectorySeparatorChar) ? vfTrimmed : vfTrimmed + Path.DirectorySeparatorChar;

        if (string.Equals(target, vfTrimmed, StringComparison.OrdinalIgnoreCase))
            return vf.VirtualPath;
        if (target.StartsWith(vfPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var rel = Path.GetRelativePath(vfTrimmed, target).Replace('\\', '/').TrimStart('/');
            return $"{vf.VirtualPath.TrimEnd('/')}/{rel}";
        }
    }

    var fullHome = Path.GetFullPath(user.HomeDir);
    var homeAnchor = Path.GetPathRoot(fullHome);
    var homeTrimmed = string.Equals(fullHome, homeAnchor, StringComparison.OrdinalIgnoreCase)
        ? fullHome
        : fullHome.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    if (string.Equals(target, homeTrimmed, StringComparison.OrdinalIgnoreCase))
        return "/";
    var homeRel = Path.GetRelativePath(homeTrimmed, target).Replace('\\', '/').TrimStart('/');
    return "/" + homeRel;
}

static bool IsHiddenSystemEntry(string name, FileAttributes attr)
{
    if (name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("$WinREAgent", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Recovery", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Config.Msi", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("found.000", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("bootTel.dat", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("DumpStack.log.tmp", StringComparison.OrdinalIgnoreCase))
        return true;

    return attr.HasFlag(FileAttributes.System);
}

static (long TotalBytes, long FreeBytes, List<DiskSpaceInfoDto> Disks) BuildMultiDiskStats(IEnumerable<(string Path, string MountName)> locations)
{
    var byDrive = new Dictionary<string, (string Root, string Label, long Total, long Free, List<string> Mounts)>(StringComparer.OrdinalIgnoreCase);
    foreach (var (rawPath, mountName) in locations)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) continue;
        try
        {
            var full = Path.GetFullPath(rawPath);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) continue;

            if (!byDrive.TryGetValue(root, out var item))
            {
                var di = new DriveInfo(root);
                if (!di.IsReady) continue;
                var vol = "";
                try { vol = di.VolumeLabel; } catch { }
                var label = string.IsNullOrWhiteSpace(vol) ? di.Name.TrimEnd('\\') : $"{di.Name.TrimEnd('\\')} ({vol})";
                item = (di.RootDirectory.FullName, label, di.TotalSize, di.AvailableFreeSpace, new List<string>());
            }

            if (!string.IsNullOrWhiteSpace(mountName) && !item.Mounts.Contains(mountName, StringComparer.OrdinalIgnoreCase))
                item.Mounts.Add(mountName);

            byDrive[root] = item;
        }
        catch { }
    }

    var disks = byDrive.Values
        .OrderBy(d => d.Root, StringComparer.OrdinalIgnoreCase)
        .Select(d => new DiskSpaceInfoDto(d.Root, d.Label, d.Total, d.Free, Math.Max(0, d.Total - d.Free), d.Mounts))
        .ToList();

    return (disks.Sum(d => d.TotalBytes), disks.Sum(d => d.FreeBytes), disks);
}

static List<MountPointDto> BuildUserMounts(UserSessionInfo user)
{
    var mounts = new List<MountPointDto>();

    void AddMount(string name, string vpath, string mapped)
    {
        long total = 0, free = 0;
        var root = "";
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(mapped)) ?? "";
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady) { total = di.TotalSize; free = di.AvailableFreeSpace; }
            }
        }
        catch { }
        mounts.Add(new MountPointDto(name, vpath, mapped, root, total, free));
    }

    AddMount("Основная папка", "/", user.HomeDir);
    foreach (var vf in user.VirtualFolders)
    {
        var label = vf.VirtualPath.TrimStart('/');
        AddMount(label, vf.VirtualPath, vf.MappedPath);
    }

    return mounts;
}

string DetectMime(string fileName)
{
    if (contentTypeProvider.TryGetContentType(fileName, out var mime))
        return mime;
    return "application/octet-stream";
}

string DetectCategory(string fileName, bool isDir)
{
    if (isDir) return "folder";
    var ext = Path.GetExtension(fileName).ToLowerInvariant();
    return ext switch
    {
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".svg" or ".bmp" or ".avif" => "image",
        ".mp4" or ".webm" or ".mkv" or ".mov" or ".avi" => "video",
        ".mp3" or ".wav" or ".flac" or ".ogg" or ".m4a" or ".aac" => "audio",
        ".pdf" => "pdf",
        ".txt" or ".md" or ".json" or ".xml" or ".yaml" or ".yml" or ".csv" or ".log" or ".ini" or ".conf" or ".cs" or ".ts" or ".tsx" or ".js" or ".py" or ".html" or ".css" or ".sql" or ".sh" or ".ps1" => "text",
        ".zip" or ".rar" or ".7z" or ".tar" or ".gz" => "archive",
        _ => "other"
    };
}

static List<string> PermissionsFromPreset(string preset) => preset.ToLowerInvariant() switch
{
    "readonly" => new() { "list", "download" },
    "readwrite" => new() { "list", "download", "upload", "overwrite", "create_dirs", "rename", "copy" },
    _ => new() { "*" }
};

static string PresetFromPermissions(List<string> perms)
{
    if (perms.Contains("*")) return "full";
    if (perms.Contains("upload") || perms.Contains("create_dirs")) return "readwrite";
    return "readonly";
}

static void CopyDirectoryRecursive(string sourceDir, string targetDir)
{
    Directory.CreateDirectory(targetDir);
    foreach (var file in Directory.GetFiles(sourceDir))
    {
        var destFile = Path.Combine(targetDir, Path.GetFileName(file));
        File.Copy(file, destFile, overwrite: true);
    }
    foreach (var dir in Directory.GetDirectories(sourceDir))
    {
        var destSub = Path.Combine(targetDir, Path.GetFileName(dir));
        CopyDirectoryRecursive(dir, destSub);
    }
}

static long ComputeDirSize(string dir, int maxFiles = 5000)
{
    long total = 0;
    int count = 0;
    var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
    try
    {
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", opts))
        {
            total += f.Length;
            if (++count >= maxFiles) break;
        }
    }
    catch { }
    return total;
}

static string? ResolveLanHost(ServerConfig cfg)
{
    if (!string.IsNullOrWhiteSpace(cfg.LocalLanHost))
        return cfg.LocalLanHost.Trim();

    string? bestIp = null;
    int bestScore = -1;

    try
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up) continue;
            if (ni.NetworkInterfaceType is NetworkInterfaceType.Loopback
                or NetworkInterfaceType.Tunnel
                or NetworkInterfaceType.Ppp) continue;

            var name = ni.Name + " " + ni.Description;
            if (name.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("HomeProxy", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("sing-box", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Radmin", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Hamachi", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Docker", StringComparison.OrdinalIgnoreCase)) continue;

            var ipProps = ni.GetIPProperties();
            var hasGateway = ipProps.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork &&
                !System.Net.IPAddress.Any.Equals(g.Address));
            var isPhysical = ni.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.Wireless80211;

            foreach (var ua in ipProps.UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                var isRfc1918 = (b[0] == 192 && b[1] == 168) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
                if (!isRfc1918) continue;

                var score = (hasGateway ? 100 : 0) + (isPhysical ? 50 : 0) +
                            (b[0] == 192 && b[1] == 168 ? 20 : b[0] == 10 ? 10 : 5);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestIp = ua.Address.ToString();
                }
            }
        }
    }
    catch { }
    return bestIp;
}

static string ResolvePublicWebUrl(HttpContext ctx, ServerConfig cfg)
{
    if (!string.IsNullOrWhiteSpace(cfg.PublicWebUrl))
        return cfg.PublicWebUrl.TrimEnd('/');
    var scheme = ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault() ?? ctx.Request.Scheme;
    var host = ctx.Request.Headers["X-Forwarded-Host"].FirstOrDefault() ?? ctx.Request.Host.Value;
    return $"{scheme}://{host}";
}

// --- Health ---
app.MapGet("/healthz", async (SftpGoClient sftpGo, CancellationToken ct) =>
{
    var sftpOk = await sftpGo.CheckHealthAsync(ct);
    return Results.Ok(new
    {
        status = sftpOk ? "ok" : "degraded",
        service = "AuraCloud.Server",
        version = UpdateService.CurrentVersion,
        sftpGoHealthy = sftpOk
    });
});

// --- Auth ---
app.MapPost("/api/auth/login", async (
    LoginRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
    CancellationToken ct) =>
{
    var loginInput = !string.IsNullOrWhiteSpace(req.Username) ? req.Username : req.Email;
    if (string.IsNullOrWhiteSpace(loginInput) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest(new { error = "Укажите логин и пароль." });

    var rawUser = loginInput.Trim();
    var clientIp = GetClientIp(ctx);

    if (await sftpGo.IsIpBannedAsync(clientIp, ct))
        return Results.Json(new { error = $"Ваш IP ({clientIp}) временно заблокирован защитой от подбора пароля. Подождите 5 минут или снимите блокировку в Панели сервера." }, statusCode: 429);

    var canonicalUser = await sftpGo.ResolveCanonicalUsernameAsync(rawUser, ct);
    if (string.IsNullOrEmpty(canonicalUser))
        return Results.Json(new { error = "Неверный логин или пароль." }, statusCode: 401);

    var jwt = await sftpGo.AuthenticateUserAsync(canonicalUser, req.Password, clientIp, ct);
    if (string.IsNullOrEmpty(jwt))
    {
        if (await sftpGo.IsIpBannedAsync(clientIp, ct))
            return Results.Json(new { error = $"Ваш IP ({clientIp}) временно заблокирован защитой от подбора пароля. Подождите 5 минут или снимите блокировку в Панели сервера." }, statusCode: 429);
        return Results.Json(new { error = "Неверный логин или пароль." }, statusCode: 401);
    }

    var cookieToken = sessions.CreateSession(canonicalUser, jwt);
    var bearerToken = sessions.CreateBearerToken(canonicalUser, jwt);
    var isHttps = ctx.Request.IsHttps ||
                  string.Equals(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

    ctx.Response.Cookies.Append(SessionService.CookieName, cookieToken, new CookieOptions
    {
        HttpOnly = true,
        Secure = isHttps,
        SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
        Expires = DateTimeOffset.UtcNow.AddDays(7),
        Path = "/"
    });

    var userEl = await sftpGo.GetUserByAdminAsync(canonicalUser, ct);
    if (userEl is null)
        return Results.Json(new { error = "Пользователь не найден." }, statusCode: 401);

    var lanHost = ResolveLanHost(config);
    var listenUri = new Uri(config.ListenUrl);
    var lanWebUrl = string.IsNullOrWhiteSpace(lanHost) ? null : $"http://{lanHost}:{listenUri.Port}";

    return Results.Ok(new
    {
        token = bearerToken,
        user = BuildUserSessionInfo(canonicalUser, userEl.Value),
        endpoints = new
        {
            webUrl = ResolvePublicWebUrl(ctx, config),
            lanHost,
            lanWebUrl
        }
    });
});

app.MapPost("/api/auth/logout", (HttpContext ctx, SessionService sessions) =>
{
    if (ctx.Request.Cookies.TryGetValue(SessionService.CookieName, out var cookie))
        sessions.RemoveSession(cookie);
    var authHeader = ctx.Request.Headers.Authorization.ToString();
    if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        sessions.RemoveSession(authHeader["Bearer ".Length..].Trim());
    ctx.Response.Cookies.Delete(SessionService.CookieName, new CookieOptions { Path = "/" });
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/auth/token", async (
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
    CancellationToken ct) =>
{
    var (session, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null || session is null) return Results.Unauthorized();
    var token = sessions.CreateBearerToken(user.Username, session.UserJwt);
    return Results.Ok(new { token, username = user.Username });
});

app.MapPost("/api/admin/local-vault-token", async (
    LocalVaultTokenRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
    CancellationToken ct) =>
{
    var remoteIp = ctx.Connection.RemoteIpAddress;
    if (remoteIp is null || !System.Net.IPAddress.IsLoopback(remoteIp))
        return Results.Forbid();

    if (string.IsNullOrWhiteSpace(config.SessionSecret) || string.IsNullOrWhiteSpace(req.SessionSecret))
        return Results.Unauthorized();

    var expected = Encoding.UTF8.GetBytes(config.SessionSecret);
    var provided = Encoding.UTF8.GetBytes(req.SessionSecret);
    if (expected.Length != provided.Length || !CryptographicOperations.FixedTimeEquals(expected, provided))
        return Results.Unauthorized();

    if (string.IsNullOrWhiteSpace(req.Username))
        return Results.BadRequest(new { error = "Укажите имя пользователя." });

    var canonical = await sftpGo.ResolveCanonicalUsernameAsync(req.Username.Trim(), ct);
    if (string.IsNullOrEmpty(canonical))
        return Results.NotFound(new { error = "Пользователь не найден." });

    var userEl = await sftpGo.GetUserByAdminAsync(canonical, ct);
    if (userEl is null || (userEl.Value.TryGetProperty("status", out var st) && st.GetInt32() != 1))
        return Results.Unauthorized();

    var token = sessions.CreateBearerToken(canonical, string.Empty);
    return Results.Ok(new { token, username = canonical });
});

app.MapGet("/api/auth/me", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var lanHost = ResolveLanHost(config);
    var listenUri = new Uri(config.ListenUrl);
    var lanWebUrl = string.IsNullOrWhiteSpace(lanHost) ? null : $"http://{lanHost}:{listenUri.Port}";
    var mounts = BuildUserMounts(user);
    var (_, _, disks) = BuildMultiDiskStats(mounts.Select(m => (m.MappedPath, m.Name)));

    return Results.Ok(new
    {
        user,
        mounts,
        disks,
        endpoints = new
        {
            webUrl = ResolvePublicWebUrl(ctx, config),
            webDavUrl = config.PublicWebDavUrl,
            sftpHost = config.PublicSftpHost,
            sftpPort = config.PublicSftpPort,
            lanHost,
            lanWebUrl
        },
        version = UpdateService.CurrentVersion
    });
});

// --- Browser E2EE Sync & Password Vault ---
app.MapGet("/api/sync/state", async (
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var state = await cloudData.GetSyncStateAsync(user.Username, ct);
    return Results.Ok(state);
});

app.MapPut("/api/sync/state", async (
    SyncStateDocument doc,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var (ok, err, saved) = await cloudData.PutSyncStateAsync(user.Username, doc, ct);
    if (!ok) return Results.Json(new { error = err }, statusCode: StatusCodes.Status413PayloadTooLarge);

    return Results.Ok(new
    {
        ok = true,
        revision = saved!.Revision,
        updatedUtc = saved.UpdatedUtc
    });
});

app.MapGet("/api/vault/rev", async (
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var status = await cloudData.GetAdminVaultStatusAsync(user.Username, ct);
    return Results.Ok(new
    {
        hasVault = status.HasVault,
        revision = status.Revision,
        updatedUtc = status.UpdatedUtc
    });
});

app.MapGet("/api/vault/state", async (
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var state = await cloudData.GetVaultStateAsync(user.Username, ct);
    return Results.Ok(state);
});

app.MapPut("/api/vault/state", async (
    VaultStateRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var (ok, conflict, err, state) = await cloudData.PutVaultStateAsync(user.Username, req, ct);
    if (conflict)
        return Results.Json(new { error = err, current = state }, statusCode: StatusCodes.Status409Conflict);
    if (!ok)
        return Results.BadRequest(new { error = err });

    return Results.Ok(new
    {
        ok = true,
        revision = state.Revision,
        updatedUtc = state.UpdatedUtc
    });
});

app.MapDelete("/api/vault/state", async (
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    await cloudData.ResetVaultStateAsync(user.Username, ct);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/vault/recovery-sync", async (
    VaultRecoverySyncRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(req.Passphrase))
        return Results.BadRequest(new { error = "Пустой ключ восстановления." });

    await cloudData.SaveRecoveryPassphraseAsync(user.Username, req.Passphrase, ct);
    return Results.Ok(new { ok = true });
});

// --- Files ---
app.MapGet("/api/files/list", async (
    string? path,
    string? q,
    bool? recursive,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "list"))
        return Results.Json(new { error = "Недостаточно прав для просмотра файлов." }, statusCode: 403);

    string targetDir;
    try
    {
        targetDir = ResolveUserPath(user, path);
    }
    catch (UnauthorizedAccessException authEx)
    {
        return Results.BadRequest(new { error = authEx.Message });
    }

    if (!Directory.Exists(targetDir))
        return Results.NotFound(new { error = "Папка не найдена." });

    var currentVirtualPath = NormalizeVirtualPath(path);
    var items = new List<FileEntryDto>();
    var query = q?.Trim();

    if (recursive == true && !string.IsNullOrWhiteSpace(query))
    {
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        var searchRoots = new List<string> { targetDir };
        if (currentVirtualPath == "/")
        {
            foreach (var vf in user.VirtualFolders)
            {
                if (Directory.Exists(vf.MappedPath) && !searchRoots.Contains(vf.MappedPath, StringComparer.OrdinalIgnoreCase))
                    searchRoots.Add(vf.MappedPath);
            }
        }

        foreach (var rootDir in searchRoots)
        {
            foreach (var fsi in new DirectoryInfo(rootDir).EnumerateFileSystemInfos("*", opts))
            {
                if (IsHiddenSystemEntry(fsi.Name, fsi.Attributes)) continue;
                var name = fsi.Name;
                if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                var isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
                long size = isDir ? 0 : ((FileInfo)fsi).Length;
                items.Add(new FileEntryDto(
                    name,
                    ToVirtualPath(user, fsi.FullName),
                    isDir,
                    size,
                    new DateTimeOffset(fsi.LastWriteTimeUtc, TimeSpan.Zero),
                    isDir ? "inode/directory" : DetectMime(name),
                    DetectCategory(name, isDir)));
                if (items.Count >= 400) break;
            }
            if (items.Count >= 400) break;
        }
    }
    else
    {
        var dirInfo = new DirectoryInfo(targetDir);
        var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (currentVirtualPath == "/")
        {
            foreach (var vf in user.VirtualFolders)
            {
                var firstSeg = vf.VirtualPath.TrimStart('/').Split('/')[0];
                if (string.IsNullOrWhiteSpace(firstSeg)) continue;
                if (!string.IsNullOrWhiteSpace(query) && !firstSeg.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                if (!addedNames.Add(firstSeg)) continue;
                var mDate = Directory.Exists(vf.MappedPath)
                    ? new DateTimeOffset(new DirectoryInfo(vf.MappedPath).LastWriteTimeUtc, TimeSpan.Zero)
                    : DateTimeOffset.UtcNow;
                items.Add(new FileEntryDto(
                    firstSeg,
                    "/" + firstSeg,
                    true,
                    0,
                    mDate,
                    "inode/directory",
                    "drive"));
            }
        }

        foreach (var d in dirInfo.EnumerateDirectories())
        {
            if (IsHiddenSystemEntry(d.Name, d.Attributes)) continue;
            if (!string.IsNullOrWhiteSpace(query) && !d.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            if (!addedNames.Add(d.Name)) continue;
            items.Add(new FileEntryDto(
                d.Name,
                ToVirtualPath(user, d.FullName),
                true,
                0,
                new DateTimeOffset(d.LastWriteTimeUtc, TimeSpan.Zero),
                "inode/directory",
                "folder"));
        }

        foreach (var f in dirInfo.EnumerateFiles())
        {
            if (IsHiddenSystemEntry(f.Name, f.Attributes)) continue;
            if (!string.IsNullOrWhiteSpace(query) && !f.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new FileEntryDto(
                f.Name,
                ToVirtualPath(user, f.FullName),
                false,
                f.Length,
                new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                DetectMime(f.Name),
                DetectCategory(f.Name, false)));
        }
    }

    var sorted = items
        .OrderByDescending(i => i.Category == "drive")
        .ThenByDescending(i => i.IsDir)
        .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    return Results.Ok(new
    {
        currentPath = currentVirtualPath,
        items = sorted
    });
});

app.MapPost("/api/files/mkdir", async (
    MkdirRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "create_dirs"))
        return Results.Json(new { error = "Недостаточно прав для создания папок." }, statusCode: 403);

    try
    {
        var target = ResolveUserPath(user, req.Path);
        Directory.CreateDirectory(target);
        return Results.Ok(new { ok = true, path = ToVirtualPath(user, target) });
    }
    catch (UnauthorizedAccessException authEx)
    {
        return Results.BadRequest(new { error = authEx.Message });
    }
});

app.MapPost("/api/files/upload", async (
    string? path,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "upload"))
        return Results.Json(new { error = "Недостаточно прав для загрузки файлов." }, statusCode: 403);

    string baseDir;
    try
    {
        baseDir = ResolveUserPath(user, path);
    }
    catch (UnauthorizedAccessException authEx)
    {
        return Results.BadRequest(new { error = authEx.Message });
    }

    Directory.CreateDirectory(baseDir);

    if (!ctx.Request.HasFormContentType ||
        !MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var mediaType) ||
        string.IsNullOrEmpty(mediaType.Boundary.Value))
    {
        return Results.BadRequest(new { error = "Ожидается multipart/form-data." });
    }

    var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!;
    var reader = new MultipartReader(boundary, ctx.Request.Body)
    {
        BodyLengthLimit = long.MaxValue,
        HeadersLengthLimit = 64 * 1024
    };

    var uploaded = new List<string>();
    var canOverwrite = HasPermission(user, "overwrite");
    var pendingRelPaths = new Queue<string>();
    var savedTempWithoutRel = new List<(string TempPath, string FallbackName)>();
    var baseVirtual = NormalizeVirtualPath(path).TrimEnd('/');
    const int CopyBufferSize = 262144;

    while (await reader.ReadNextSectionAsync(ct) is { } section)
    {
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd))
            continue;

        var fieldName = HeaderUtilities.RemoveQuotes(cd.Name).Value;
        var hasFile = cd.FileName.HasValue || cd.FileNameStar.HasValue;

        if (!hasFile && string.Equals(fieldName, "relativePath", StringComparison.OrdinalIgnoreCase))
        {
            using var sr = new StreamReader(section.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
            var relVal = (await sr.ReadToEndAsync(ct)).Trim();
            if (savedTempWithoutRel.Count > 0 && !string.IsNullOrWhiteSpace(relVal))
            {
                var (tmp, _) = savedTempWithoutRel[0];
                savedTempWithoutRel.RemoveAt(0);
                var safeRel = relVal.Replace('\\', '/').TrimStart('/');
                if (!string.IsNullOrWhiteSpace(safeRel))
                {
                    string finalPath;
                    try
                    {
                        finalPath = ResolveUserPath(user, $"{baseVirtual}/{safeRel}");
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        try { File.Delete(tmp); } catch { }
                        return Results.BadRequest(new { error = ex.Message });
                    }
                    if (File.Exists(finalPath) && !canOverwrite)
                    {
                        try { File.Delete(tmp); } catch { }
                        return Results.Json(new { error = $"Файл {Path.GetFileName(finalPath)} уже существует (перезапись запрещена)." }, statusCode: 403);
                    }
                    var parentDir = Path.GetDirectoryName(finalPath);
                    if (!string.IsNullOrEmpty(parentDir)) Directory.CreateDirectory(parentDir);
                    File.Move(tmp, finalPath, overwrite: canOverwrite);
                    uploaded.Add(ToVirtualPath(user, finalPath));
                }
            }
            else
            {
                pendingRelPaths.Enqueue(relVal);
            }
            continue;
        }

        if (!hasFile) continue;

        var rawFileName = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value ?? "file";
        if (pendingRelPaths.Count > 0)
        {
            var relVal = pendingRelPaths.Dequeue();
            var safeRel = (string.IsNullOrWhiteSpace(relVal) ? rawFileName : relVal).Replace('\\', '/').TrimStart('/');
            if (string.IsNullOrWhiteSpace(safeRel)) continue;

            string destPath;
            try
            {
                destPath = ResolveUserPath(user, $"{baseVirtual}/{safeRel}");
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            if (File.Exists(destPath) && !canOverwrite)
                return Results.Json(new { error = $"Файл {Path.GetFileName(destPath)} уже существует (перезапись запрещена)." }, statusCode: 403);

            var parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                try
                {
                    await section.Body.CopyToAsync(fs, CopyBufferSize, ct);
                }
                catch
                {
                    await fs.DisposeAsync();
                    try { File.Delete(destPath); } catch { }
                    throw;
                }
            }
            uploaded.Add(ToVirtualPath(user, destPath));
        }
        else
        {
            var safeName = Path.GetFileName(rawFileName.Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(safeName)) safeName = "upload.bin";
            var tmpPath = Path.Combine(baseDir, $".auracloud_tmp_{Guid.NewGuid():N}");
            await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                try
                {
                    await section.Body.CopyToAsync(fs, CopyBufferSize, ct);
                }
                catch
                {
                    await fs.DisposeAsync();
                    try { File.Delete(tmpPath); } catch { }
                    throw;
                }
            }
            savedTempWithoutRel.Add((tmpPath, safeName));
        }
    }

    foreach (var (tmp, fallbackName) in savedTempWithoutRel)
    {
        string destPath;
        try
        {
            destPath = ResolveUserPath(user, $"{baseVirtual}/{fallbackName}");
        }
        catch (UnauthorizedAccessException ex)
        {
            try { File.Delete(tmp); } catch { }
            return Results.BadRequest(new { error = ex.Message });
        }
        if (File.Exists(destPath) && !canOverwrite)
        {
            try { File.Delete(tmp); } catch { }
            return Results.Json(new { error = $"Файл {Path.GetFileName(destPath)} уже существует (перезапись запрещена)." }, statusCode: 403);
        }
        File.Move(tmp, destPath, overwrite: canOverwrite);
        uploaded.Add(ToVirtualPath(user, destPath));
    }

    return Results.Ok(new { ok = true, uploaded });
});

app.MapGet("/api/files/download", async (
    string path,
    bool? inline,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "download"))
        return Results.Json(new { error = "Недостаточно прав для скачивания." }, statusCode: 403);

    string target;
    try
    {
        target = ResolveUserPath(user, path);
    }
    catch (UnauthorizedAccessException authEx)
    {
        return Results.BadRequest(new { error = authEx.Message });
    }

    if (!File.Exists(target))
        return Results.NotFound(new { error = "Файл не найден." });

    return ServePhysicalFile(ctx, target, inline == true);
});

app.MapPost("/api/files/download-zip", async (
    DownloadZipRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "download"))
        return Results.Json(new { error = "Недостаточно прав для скачивания." }, statusCode: 403);

    var (resolved, errorResult) = ResolveZipRequestPaths(user, req.Paths);
    if (errorResult is not null) return errorResult;

    var syncIo = ctx.Features.Get<IHttpBodyControlFeature>();
    if (syncIo is not null)
        syncIo.AllowSynchronousIO = true;

    ctx.Response.ContentType = "application/zip";
    ctx.Response.Headers.ContentDisposition = "attachment; filename=\"auracloud-archive.zip\"";

    await ZipDownloadService.WriteZipArchiveAsync(ctx.Response.Body, resolved, null, ct);
    return Results.Empty;
});

app.MapPost("/api/files/download-zip/prepare", async (
    DownloadZipRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    ZipDownloadService zipSvc,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "download"))
        return Results.Json(new { error = "Недостаточно прав для скачивания." }, statusCode: 403);

    var (resolved, errorResult) = ResolveZipRequestPaths(user, req.Paths);
    if (errorResult is not null) return errorResult;

    var archiveName = req.Paths!.Count == 1
        ? (Path.GetFileName(resolved[0].TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)) is { Length: > 0 } single
            ? $"{single}.zip"
            : (req.Paths[0].Trim('/').Split('/').LastOrDefault() is { Length: > 0 } vSeg ? $"{vSeg}.zip" : "auracloud-archive.zip"))
        : "auracloud-archive.zip";

    var job = zipSvc.StartPrepare(user.Username, resolved, archiveName);
    return Results.Ok(new
    {
        jobId = job.JobId,
        status = job.Status,
        totalBytes = job.TotalBytes,
        processedBytes = job.ProcessedBytes,
        fileName = job.FileName
    });
});

app.MapGet("/api/files/download-zip/status/{jobId}", async (
    string jobId,
    HttpContext ctx,
    SftpGoClient sftpGo,
    ZipDownloadService zipSvc,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var job = zipSvc.GetJobForUser(jobId, user.Username);
    if (job is null)
        return Results.NotFound(new { error = "Задача архивации не найдена или истекла." });

    return Results.Ok(new
    {
        jobId = job.JobId,
        status = job.Status,
        totalBytes = job.TotalBytes,
        processedBytes = job.ProcessedBytes,
        fileName = job.FileName,
        error = job.Error
    });
});

app.MapGet("/api/files/download-zip/file/{jobId}", async (
    string jobId,
    HttpContext ctx,
    SftpGoClient sftpGo,
    ZipDownloadService zipSvc,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "download"))
        return Results.Json(new { error = "Недостаточно прав для скачивания." }, statusCode: 403);

    var job = zipSvc.GetJobForUser(jobId, user.Username);
    if (job is null || job.Status != "ready" || !File.Exists(job.ZipFilePath))
        return Results.NotFound(new { error = "Архив ещё не готов или истёк срок хранения." });

    return ServePhysicalFile(ctx, job.ZipFilePath, inline: false, forcedContentType: "application/zip", forcedFileName: job.FileName);
});

IResult ServePhysicalFile(HttpContext ctx, string target, bool inline, string? forcedContentType = null, string? forcedFileName = null)
{
    var fi = new FileInfo(target);
    var etag = new EntityTagHeaderValue($"\"{fi.Length:x}-{fi.LastWriteTimeUtc.Ticks:x}\"");
    if (inline)
        ctx.Response.Headers.CacheControl = "private, max-age=300";

    var fileName = forcedFileName ?? Path.GetFileName(target);
    var mime = forcedContentType ?? DetectMime(fileName);
    return Results.File(
        target,
        contentType: mime,
        fileDownloadName: inline ? null : fileName,
        lastModified: new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
        entityTag: etag,
        enableRangeProcessing: true);
}

(List<string> Resolved, IResult? ErrorResult) ResolveZipRequestPaths(UserSessionInfo user, List<string>? paths)
{
    if (paths is null || paths.Count == 0)
        return (new List<string>(), Results.BadRequest(new { error = "Не выбраны файлы для архивации." }));

    var resolved = new List<string>();
    try
    {
        foreach (var p in paths)
        {
            var full = ResolveUserPath(user, p);
            if (File.Exists(full) || Directory.Exists(full))
                resolved.Add(full);
        }
    }
    catch (UnauthorizedAccessException ex)
    {
        return (new List<string>(), Results.BadRequest(new { error = ex.Message }));
    }

    if (resolved.Count == 0)
        return (new List<string>(), Results.NotFound(new { error = "Выбранные объекты не найдены." }));

    return (resolved, null);
}

app.MapPost("/api/files/rename", async (
    RenameRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "rename"))
        return Results.Json(new { error = "Недостаточно прав для переименования." }, statusCode: 403);

    try
    {
        if (IsMountRoot(user, req.FromPath))
            return Results.BadRequest(new { error = "Нельзя переименовать корневую папку или подключённый раздел." });

        var from = ResolveUserPath(user, req.FromPath);
        var to = ResolveUserPath(user, req.ToPath);

        var destParent = Path.GetDirectoryName(to);
        if (!string.IsNullOrEmpty(destParent))
            Directory.CreateDirectory(destParent);

        var sameVolume = string.Equals(
            Path.GetPathRoot(from),
            Path.GetPathRoot(to),
            StringComparison.OrdinalIgnoreCase);

        if (File.Exists(from))
        {
            if (sameVolume)
                File.Move(from, to, overwrite: false);
            else
            {
                File.Copy(from, to, overwrite: false);
                File.Delete(from);
            }
        }
        else if (Directory.Exists(from))
        {
            if (sameVolume)
                Directory.Move(from, to);
            else
            {
                CopyDirectoryRecursive(from, to);
                Directory.Delete(from, recursive: true);
            }
        }
        else
            return Results.NotFound(new { error = "Объект не найден." });

        return Results.Ok(new { ok = true, path = ToVirtualPath(user, to) });
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapPost("/api/files/copy", async (
    CopyRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "copy") && !HasPermission(user, "upload"))
        return Results.Json(new { error = "Недостаточно прав для копирования." }, statusCode: 403);

    try
    {
        var from = ResolveUserPath(user, req.FromPath);
        var to = ResolveUserPath(user, req.ToPath);

        if (Directory.Exists(from) &&
            to.StartsWith(from.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return Results.BadRequest(new { error = "Нельзя скопировать папку внутрь самой себя." });
        }

        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(to) ?? user.HomeDir;
            var isDir = Directory.Exists(from);
            var stem = isDir ? Path.GetFileName(from) : Path.GetFileNameWithoutExtension(from);
            var ext = isDir ? "" : Path.GetExtension(from);
            for (int i = 1; i < 1000; i++)
            {
                var suffix = i == 1 ? " — копия" : $" — копия ({i})";
                var candidate = Path.Combine(dir, $"{stem}{suffix}{ext}");
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    to = candidate;
                    break;
                }
            }
        }

        var destParent = Path.GetDirectoryName(to);
        if (!string.IsNullOrEmpty(destParent))
            Directory.CreateDirectory(destParent);

        if (File.Exists(from))
            File.Copy(from, to, overwrite: HasPermission(user, "overwrite"));
        else if (Directory.Exists(from))
            CopyDirectoryRecursive(from, to);
        else
            return Results.NotFound(new { error = "Объект не найден." });

        return Results.Ok(new { ok = true, path = ToVirtualPath(user, to) });
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

app.MapDelete("/api/files/item", async (
    string path,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();
    if (!HasPermission(user, "delete"))
        return Results.Json(new { error = "Недостаточно прав для удаления." }, statusCode: 403);

    try
    {
        if (IsMountRoot(user, path))
            return Results.BadRequest(new { error = "Нельзя удалить корневую папку или подключённый раздел." });

        var target = ResolveUserPath(user, path);
        if (File.Exists(target))
            File.Delete(target);
        else if (Directory.Exists(target))
            Directory.Delete(target, recursive: true);
        else
            return Results.NotFound(new { error = "Объект не найден." });

        return Results.Ok(new { ok = true });
    }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
    {
        return Results.BadRequest(new { error = ex.Message });
    }
});

// --- Storage Stats ---
app.MapGet("/api/storage/stats", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    var mounts = BuildUserMounts(user);
    var (diskTotal, diskFree, disks) = BuildMultiDiskStats(mounts.Select(m => (m.MappedPath, m.Name)));

    long usedBytes = user.UsedQuotaSize > 0
        ? user.UsedQuotaSize
        : ComputeDirSize(user.HomeDir, 2000) + user.VirtualFolders.Sum(vf => ComputeDirSize(vf.MappedPath, 1000));

    return Results.Ok(new
    {
        quotaSize = user.QuotaSize,
        usedBytes,
        diskTotalBytes = diskTotal,
        diskFreeBytes = diskFree,
        disks,
        mounts,
        version = UpdateService.CurrentVersion
    });
});

// --- Shares ---
app.MapGet("/api/shares", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (session, _) = await RequireUserAsync(ctx, sftpGo, ct);
    if (session is null) return Results.Unauthorized();

    var shares = await sftpGo.ListUserSharesAsync(session.UserJwt, ct);
    return Results.Ok(new
    {
        publicBaseUrl = ResolvePublicWebUrl(ctx, config),
        shares
    });
});

app.MapPost("/api/shares", async (
    CreateShareRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (session, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (session is null || user is null) return Results.Unauthorized();

    if (req.Paths is null || req.Paths.Count == 0)
        return Results.BadRequest(new { error = "Укажите хотя бы один файл или папку." });

    var normalizedPaths = req.Paths.Select(p => "/" + p.Replace('\\', '/').TrimStart('/')).ToList();
    var scope = req.Scope is { Count: > 0 } ? req.Scope : new List<string> { "read" };

    var payload = new Dictionary<string, object?>
    {
        ["name"] = string.IsNullOrWhiteSpace(req.Name) ? Path.GetFileName(normalizedPaths[0].TrimEnd('/')) : req.Name.Trim(),
        ["paths"] = normalizedPaths,
        ["scope"] = scope,
        ["expires_at"] = req.ExpiresAtUnixMs ?? 0,
        ["max_tokens"] = req.MaxTokens ?? 0
    };
    if (!string.IsNullOrEmpty(req.Password))
        payload["password"] = req.Password;

    var (ok, body) = await sftpGo.CreateUserShareAsync(session.UserJwt, payload, ct);
    if (!ok)
        return Results.BadRequest(new { error = body });

    using var doc = JsonDocument.Parse(body);
    return Results.Ok(new
    {
        publicBaseUrl = ResolvePublicWebUrl(ctx, config),
        share = doc.RootElement.Clone()
    });
});

app.MapDelete("/api/shares/{id}", async (
    string id,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (session, _) = await RequireUserAsync(ctx, sftpGo, ct);
    if (session is null) return Results.Unauthorized();

    var ok = await sftpGo.DeleteUserShareAsync(session.UserJwt, id, ct);
    return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Ссылка не найдена." });
});

// --- Public Shares (no user account required; supports passwordless download + Range + ZIP) ---
var shareTokenSecret = SHA256.HashData(Encoding.UTF8.GetBytes($"{config.SftpGoAdminPassword}|auracloud-share-signing"));

string CreatePublicShareToken(string shareId)
{
    var exp = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
    var data = $"{shareId}|{exp}";
    var sig = Convert.ToHexString(HMACSHA256.HashData(shareTokenSecret, Encoding.UTF8.GetBytes(data)));
    return $"{exp}.{sig}";
}

bool VerifyPublicShareToken(string shareId, string? token)
{
    if (string.IsNullOrWhiteSpace(token)) return false;
    var parts = token.Split('.', 2);
    if (parts.Length != 2 || !long.TryParse(parts[0], out var exp)) return false;
    if (DateTimeOffset.FromUnixTimeSeconds(exp) < DateTimeOffset.UtcNow) return false;
    var expected = Convert.ToHexString(HMACSHA256.HashData(shareTokenSecret, Encoding.UTF8.GetBytes($"{shareId}|{exp}")));
    return CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(parts[1].ToUpperInvariant()),
        Encoding.UTF8.GetBytes(expected));
}

string ResolveShareChildPath(string shareRootPhysical, string? subPath)
{
    var rootFull = Path.GetFullPath(shareRootPhysical);
    var rootAnchor = Path.GetPathRoot(rootFull);
    var trimmedRoot = string.Equals(rootFull, rootAnchor, StringComparison.OrdinalIgnoreCase)
        ? rootFull
        : rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    if (string.IsNullOrWhiteSpace(subPath) || subPath.Trim() is "/" or "\\")
        return trimmedRoot;

    var clean = subPath.Replace('\\', '/').Trim('/');
    var segs = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
    foreach (var seg in segs)
    {
        if (seg is "." or "..")
            throw new UnauthorizedAccessException("Недопустимый путь.");
    }
    var combined = Path.GetFullPath(Path.Combine(new[] { trimmedRoot }.Concat(segs).ToArray()));
    var prefix = trimmedRoot.EndsWith(Path.DirectorySeparatorChar) ? trimmedRoot : trimmedRoot + Path.DirectorySeparatorChar;
    if (!string.Equals(combined, trimmedRoot, StringComparison.OrdinalIgnoreCase) &&
        !combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        throw new UnauthorizedAccessException("Доступ за пределы общей папки запрещён.");
    return combined;
}

bool IsStartRangeRequest(HttpRequest req)
{
    var range = req.Headers.Range.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(range)) return true;
    return range.StartsWith("bytes=0-", StringComparison.OrdinalIgnoreCase);
}

app.MapGet("/api/public/shares/{id}", async (
    string id,
    int? root,
    string? sub,
    string? token,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var share = await sftpGo.GetShareByAdminAsync(id, ct);
    if (share is null)
        return Results.NotFound(new { error = "Ссылка не найдена или была удалена." });

    var s = share.Value;
    var name = s.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? id) : id;
    var expiresAt = s.TryGetProperty("expires_at", out var exEl) && exEl.TryGetInt64(out var expMs) ? expMs : 0L;
    var maxTokens = s.TryGetProperty("max_tokens", out var mtEl) && mtEl.TryGetInt64(out var mt) ? mt : 0L;
    var usedTokens = s.TryGetProperty("used_tokens", out var utEl) && utEl.TryGetInt64(out var ut) ? ut : 0L;

    if (expiresAt > 0 && expiresAt < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
        return Results.Json(new { error = "Срок действия ссылки истёк." }, statusCode: 410);
    if (maxTokens > 0 && usedTokens >= maxTokens)
        return Results.Json(new { error = "Лимит скачиваний по ссылке исчерпан." }, statusCode: 410);

    var storedPass = s.TryGetProperty("password", out var pwEl) ? pwEl.GetString() : null;
    var hasPass = !string.IsNullOrEmpty(storedPass) ||
                  (s.TryGetProperty("has_password", out var hpEl) && hpEl.ValueKind == JsonValueKind.True);
    var hdrToken = ctx.Request.Headers["X-Share-Token"].FirstOrDefault();
    var effectiveToken = string.IsNullOrWhiteSpace(token) ? hdrToken : token;

    if (hasPass && !VerifyPublicShareToken(id, effectiveToken))
    {
        return Results.Ok(new
        {
            id,
            name,
            locked = true,
            hasPassword = true,
            expiresAt
        });
    }

    var ownerName = s.TryGetProperty("username", out var owEl) ? owEl.GetString() : null;
    if (string.IsNullOrWhiteSpace(ownerName))
        return Results.NotFound(new { error = "Владелец ссылки не найден." });

    var ownerEl = await sftpGo.GetUserByAdminAsync(ownerName, ct);
    if (ownerEl is null)
        return Results.NotFound(new { error = "Владелец ссылки не найден." });

    var owner = BuildUserSessionInfo(ownerName, ownerEl.Value);
    var sharePaths = new List<string>();
    if (s.TryGetProperty("paths", out var pathsEl) && pathsEl.ValueKind == JsonValueKind.Array)
    {
        foreach (var p in pathsEl.EnumerateArray())
        {
            var str = p.GetString();
            if (!string.IsNullOrWhiteSpace(str))
                sharePaths.Add(str);
        }
    }
    if (sharePaths.Count == 0)
        return Results.NotFound(new { error = "К этой ссылке не привязаны файлы." });

    var allowWrite = false;
    if (s.TryGetProperty("scope", out var scEl))
    {
        if (scEl.ValueKind == JsonValueKind.Number && scEl.TryGetInt32(out var scInt))
            allowWrite = (scInt & 2) != 0 || scInt >= 3;
        else if (scEl.ValueKind == JsonValueKind.Array)
            allowWrite = scEl.EnumerateArray().Any(x => string.Equals(x.GetString(), "write", StringComparison.OrdinalIgnoreCase));
    }

    // Single file share
    if (sharePaths.Count == 1)
    {
        string singleFull;
        try { singleFull = ResolveUserPath(owner, sharePaths[0]); }
        catch { return Results.NotFound(new { error = "Файл недоступен." }); }

        if (File.Exists(singleFull))
        {
            var fi = new FileInfo(singleFull);
            var fname = fi.Name;
            return Results.Ok(new
            {
                id,
                name,
                locked = false,
                hasPassword = hasPass,
                allowWrite = false,
                expiresAt,
                isSingleFile = true,
                singleFile = new FileEntryDto(
                    fname,
                    "/" + fname,
                    false,
                    fi.Length,
                    new DateTimeOffset(fi.LastWriteTimeUtc, TimeSpan.Zero),
                    DetectMime(fname),
                    DetectCategory(fname, false)),
                rootIndex = 0,
                currentSub = "",
                rootCount = 1,
                entries = Array.Empty<FileEntryDto>()
            });
        }
    }

    var idx = root ?? (sharePaths.Count == 1 ? 0 : -1);
    var entries = new List<FileEntryDto>();
    var cleanSub = (sub ?? "").Replace('\\', '/').Trim('/');

    if (idx < 0 && sharePaths.Count > 1)
    {
        for (var i = 0; i < sharePaths.Count; i++)
        {
            try
            {
                var pFull = ResolveUserPath(owner, sharePaths[i]);
                var isDir = Directory.Exists(pFull);
                if (!isDir && !File.Exists(pFull)) continue;
                var displayName = Path.GetFileName(pFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrWhiteSpace(displayName)) displayName = sharePaths[i];
                var len = isDir ? 0 : new FileInfo(pFull).Length;
                var wt = isDir ? Directory.GetLastWriteTimeUtc(pFull) : File.GetLastWriteTimeUtc(pFull);
                entries.Add(new FileEntryDto(
                    displayName,
                    $"root:{i}",
                    isDir,
                    len,
                    new DateTimeOffset(wt, TimeSpan.Zero),
                    isDir ? "inode/directory" : DetectMime(displayName),
                    DetectCategory(displayName, isDir)));
            }
            catch { }
        }
        return Results.Ok(new
        {
            id,
            name,
            locked = false,
            hasPassword = hasPass,
            allowWrite = false,
            expiresAt,
            isSingleFile = false,
            rootIndex = -1,
            currentSub = "",
            rootCount = sharePaths.Count,
            entries
        });
    }

    if (idx < 0 || idx >= sharePaths.Count)
        return Results.BadRequest(new { error = "Некорректный индекс каталога." });

    string targetDir;
    try
    {
        var basePhysical = ResolveUserPath(owner, sharePaths[idx]);
        targetDir = ResolveShareChildPath(basePhysical, cleanSub);
    }
    catch (UnauthorizedAccessException authEx)
    {
        return Results.BadRequest(new { error = authEx.Message });
    }

    if (!Directory.Exists(targetDir))
        return Results.NotFound(new { error = "Папка не найдена." });

    foreach (var fsi in new DirectoryInfo(targetDir).EnumerateFileSystemInfos())
    {
        if (IsHiddenSystemEntry(fsi.Name, fsi.Attributes)) continue;
        var isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
        var rel = string.IsNullOrEmpty(cleanSub) ? fsi.Name : $"{cleanSub}/{fsi.Name}";
        entries.Add(new FileEntryDto(
            fsi.Name,
            rel,
            isDir,
            isDir ? 0 : ((FileInfo)fsi).Length,
            new DateTimeOffset(fsi.LastWriteTimeUtc, TimeSpan.Zero),
            isDir ? "inode/directory" : DetectMime(fsi.Name),
            DetectCategory(fsi.Name, isDir)));
    }

    var sorted = entries.OrderByDescending(x => x.IsDir).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
    return Results.Ok(new
    {
        id,
        name,
        locked = false,
        hasPassword = hasPass,
        allowWrite,
        expiresAt,
        isSingleFile = false,
        rootIndex = idx,
        currentSub = cleanSub,
        rootCount = sharePaths.Count,
        entries = sorted
    });
});

app.MapPost("/api/public/shares/{id}/unlock", async (
    string id,
    ShareUnlockRequest req,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var share = await sftpGo.GetShareByAdminAsync(id, ct);
    if (share is null)
        return Results.NotFound(new { error = "Ссылка не найдена." });

    var storedPass = share.Value.TryGetProperty("password", out var pwEl) ? pwEl.GetString() : null;
    if (string.IsNullOrEmpty(storedPass))
        return Results.Ok(new { token = CreatePublicShareToken(id) });

    var ok = await sftpGo.VerifySharePasswordAsync(id, storedPass, req.Password ?? string.Empty, ct);
    if (!ok)
        return Results.Json(new { error = "Неверный пароль для этой ссылки." }, statusCode: 403);

    return Results.Ok(new { token = CreatePublicShareToken(id) });
});

app.MapGet("/api/public/shares/{id}/download", async (
    string id,
    int? root,
    string? sub,
    string? token,
    bool? inline,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var share = await sftpGo.GetShareByAdminAsync(id, ct);
    if (share is null) return Results.NotFound(new { error = "Ссылка не найдена." });

    var s = share.Value;
    var expiresAt = s.TryGetProperty("expires_at", out var exEl) && exEl.TryGetInt64(out var expMs) ? expMs : 0L;
    var maxTokens = s.TryGetProperty("max_tokens", out var mtEl) && mtEl.TryGetInt64(out var mt) ? mt : 0L;
    var usedTokens = s.TryGetProperty("used_tokens", out var utEl) && utEl.TryGetInt64(out var ut) ? ut : 0L;
    if ((expiresAt > 0 && expiresAt < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) || (maxTokens > 0 && usedTokens >= maxTokens))
        return Results.Json(new { error = "Ссылка больше не активна." }, statusCode: 410);

    var storedPass = s.TryGetProperty("password", out var pwEl) ? pwEl.GetString() : null;
    if (!string.IsNullOrEmpty(storedPass) && !VerifyPublicShareToken(id, token))
        return Results.Unauthorized();

    var ownerName = s.TryGetProperty("username", out var owEl) ? owEl.GetString() : null;
    var ownerEl = string.IsNullOrWhiteSpace(ownerName) ? null : await sftpGo.GetUserByAdminAsync(ownerName, ct);
    if (ownerEl is null || string.IsNullOrWhiteSpace(ownerName))
        return Results.NotFound(new { error = "Владелец ссылки не найден." });

    var owner = BuildUserSessionInfo(ownerName, ownerEl.Value);
    var sharePaths = s.TryGetProperty("paths", out var pEl) && pEl.ValueKind == JsonValueKind.Array
        ? pEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
        : new List<string>();
    var idx = root ?? 0;
    if (idx < 0 || idx >= sharePaths.Count)
        return Results.NotFound(new { error = "Файл не найден." });

    string target;
    try
    {
        var basePhysical = ResolveUserPath(owner, sharePaths[idx]);
        target = File.Exists(basePhysical) && string.IsNullOrWhiteSpace(sub)
            ? basePhysical
            : ResolveShareChildPath(basePhysical, sub);
    }
    catch (UnauthorizedAccessException exMsg)
    {
        return Results.BadRequest(new { error = exMsg.Message });
    }

    if (!File.Exists(target))
        return Results.NotFound(new { error = "Файл не найден." });

    if (IsStartRangeRequest(ctx.Request))
        _ = sftpGo.IncrementShareTokensAsync(id, CancellationToken.None);

    return ServePhysicalFile(ctx, target, inline == true);
});

app.MapPost("/api/public/shares/{id}/zip/prepare", async (
    string id,
    PublicShareZipRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    ZipDownloadService zipSvc,
    CancellationToken ct) =>
{
    var share = await sftpGo.GetShareByAdminAsync(id, ct);
    if (share is null) return Results.NotFound(new { error = "Ссылка не найдена." });
    var s = share.Value;
    var expiresAt = s.TryGetProperty("expires_at", out var exEl) && exEl.TryGetInt64(out var expMs) ? expMs : 0L;
    var maxTokens = s.TryGetProperty("max_tokens", out var mtEl) && mtEl.TryGetInt64(out var mt) ? mt : 0L;
    var usedTokens = s.TryGetProperty("used_tokens", out var utEl) && utEl.TryGetInt64(out var ut) ? ut : 0L;
    if ((expiresAt > 0 && expiresAt < DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) || (maxTokens > 0 && usedTokens >= maxTokens))
        return Results.Json(new { error = "Ссылка больше не активна." }, statusCode: 410);

    var storedPass = s.TryGetProperty("password", out var pwEl) ? pwEl.GetString() : null;
    var hdrToken = ctx.Request.Headers["X-Share-Token"].FirstOrDefault();
    var effectiveToken = string.IsNullOrWhiteSpace(req.Token) ? hdrToken : req.Token;
    if (!string.IsNullOrEmpty(storedPass) && !VerifyPublicShareToken(id, effectiveToken))
        return Results.Unauthorized();

    var ownerName = s.TryGetProperty("username", out var owEl) ? owEl.GetString() : null;
    var ownerEl = string.IsNullOrWhiteSpace(ownerName) ? null : await sftpGo.GetUserByAdminAsync(ownerName, ct);
    if (ownerEl is null || string.IsNullOrWhiteSpace(ownerName))
        return Results.NotFound(new { error = "Владелец ссылки не найден." });

    var owner = BuildUserSessionInfo(ownerName, ownerEl.Value);
    var sharePaths = s.TryGetProperty("paths", out var pEl) && pEl.ValueKind == JsonValueKind.Array
        ? pEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
        : new List<string>();
    var resolved = new List<string>();

    try
    {
        if (req.Items is { Count: > 0 } && (req.RootIndex ?? 0) >= 0 && (req.RootIndex ?? 0) < sharePaths.Count)
        {
            var basePhysical = ResolveUserPath(owner, sharePaths[req.RootIndex ?? 0]);
            foreach (var subItem in req.Items)
            {
                var full = ResolveShareChildPath(basePhysical, subItem);
                if (File.Exists(full) || Directory.Exists(full))
                    resolved.Add(full);
            }
        }
        else if ((req.RootIndex ?? -1) >= 0 && (req.RootIndex ?? 0) < sharePaths.Count)
        {
            var basePhysical = ResolveUserPath(owner, sharePaths[req.RootIndex ?? 0]);
            var full = ResolveShareChildPath(basePhysical, req.SubPath);
            if (File.Exists(full) || Directory.Exists(full))
                resolved.Add(full);
        }
        else
        {
            foreach (var p in sharePaths)
            {
                var full = ResolveUserPath(owner, p);
                if (File.Exists(full) || Directory.Exists(full))
                    resolved.Add(full);
            }
        }
    }
    catch (UnauthorizedAccessException exMsg)
    {
        return Results.BadRequest(new { error = exMsg.Message });
    }

    if (resolved.Count == 0)
        return Results.NotFound(new { error = "Не найдены файлы для архивации." });

    var shareName = s.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "share") : "share";
    var cleanZipName = new string(shareName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
    var job = zipSvc.StartPrepare($"share:{id}", resolved, $"{(string.IsNullOrWhiteSpace(cleanZipName) ? "auracloud-share" : cleanZipName)}.zip");
    _ = sftpGo.IncrementShareTokensAsync(id, CancellationToken.None);
    return Results.Ok(new { jobId = job.JobId, status = job.Status, totalBytes = job.TotalBytes, fileName = job.FileName });
});

app.MapGet("/api/public/shares/{id}/zip/status/{jobId}", (string id, string jobId, ZipDownloadService zipSvc) =>
{
    var job = zipSvc.GetJobForUser(jobId, $"share:{id}");
    if (job is null) return Results.NotFound(new { error = "Задача не найдена." });
    return Results.Ok(new
    {
        jobId = job.JobId,
        status = job.Status,
        totalBytes = job.TotalBytes,
        processedBytes = job.ProcessedBytes,
        fileName = job.FileName,
        error = job.Error
    });
});

app.MapGet("/api/public/shares/{id}/zip/file/{jobId}", (string id, string jobId, HttpContext ctx, ZipDownloadService zipSvc) =>
{
    var job = zipSvc.GetJobForUser(jobId, $"share:{id}");
    if (job is null || job.Status != "ready" || !File.Exists(job.ZipFilePath))
        return Results.NotFound(new { error = "Архив ещё не готов." });
    return ServePhysicalFile(ctx, job.ZipFilePath, inline: false, forcedContentType: "application/zip", forcedFileName: job.FileName);
});

app.MapPost("/api/public/shares/{id}/upload", async (
    string id,
    int? root,
    string? sub,
    string? token,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var share = await sftpGo.GetShareByAdminAsync(id, ct);
    if (share is null) return Results.NotFound(new { error = "Ссылка не найдена." });
    var s = share.Value;
    var allowWrite = s.TryGetProperty("scope", out var scEl) && (
        (scEl.ValueKind == JsonValueKind.Number && scEl.TryGetInt32(out var si) && ((si & 2) != 0 || si >= 3)) ||
        (scEl.ValueKind == JsonValueKind.Array && scEl.EnumerateArray().Any(x => string.Equals(x.GetString(), "write", StringComparison.OrdinalIgnoreCase))));
    if (!allowWrite) return Results.Json(new { error = "Загрузка по этой ссылке запрещена." }, statusCode: 403);

    var storedPass = s.TryGetProperty("password", out var pwEl) ? pwEl.GetString() : null;
    var hdrToken = ctx.Request.Headers["X-Share-Token"].FirstOrDefault();
    if (!string.IsNullOrEmpty(storedPass) && !VerifyPublicShareToken(id, string.IsNullOrWhiteSpace(token) ? hdrToken : token))
        return Results.Unauthorized();

    var ownerName = s.TryGetProperty("username", out var owEl) ? owEl.GetString() : null;
    var ownerEl = string.IsNullOrWhiteSpace(ownerName) ? null : await sftpGo.GetUserByAdminAsync(ownerName, ct);
    if (ownerEl is null || string.IsNullOrWhiteSpace(ownerName))
        return Results.NotFound(new { error = "Владелец ссылки не найден." });

    var owner = BuildUserSessionInfo(ownerName, ownerEl.Value);
    var sharePaths = s.TryGetProperty("paths", out var pEl) && pEl.ValueKind == JsonValueKind.Array
        ? pEl.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
        : new List<string>();
    var idx = root ?? 0;
    if (idx < 0 || idx >= sharePaths.Count)
        return Results.BadRequest(new { error = "Некорректный каталог." });

    var targetDir = ResolveShareChildPath(ResolveUserPath(owner, sharePaths[idx]), sub);
    if (!Directory.Exists(targetDir))
        return Results.NotFound(new { error = "Папка для загрузки не найдена." });

    var reqCt = ctx.Request.ContentType ?? string.Empty;
    if (!MediaTypeHeaderValue.TryParse(reqCt, out var mediaType) || string.IsNullOrEmpty(mediaType.Boundary.Value))
        return Results.BadRequest(new { error = "Ожидается multipart/form-data." });

    var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value!;
    var reader = new MultipartReader(boundary, ctx.Request.Body);
    var saved = 0;
    MultipartSection? section;
    while ((section = await reader.ReadNextSectionAsync(ct)) != null)
    {
        if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd) || !cd.DispositionType.Equals("form-data"))
            continue;
        var fileName = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value;
        if (string.IsNullOrWhiteSpace(fileName)) continue;
        var safeFile = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeFile)) continue;
        var destPath = ResolveShareChildPath(targetDir, safeFile);
        await using var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await section.Body.CopyToAsync(fs, 262144, ct);
        saved++;
    }

    return Results.Ok(new { uploaded = saved });
});

// --- Device Quick-Connect ---
app.MapGet("/api/device/profile", async (string? username, HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();

    var targetUser = current;
    if (!string.IsNullOrWhiteSpace(username) && !string.Equals(username.Trim(), current.Username, StringComparison.OrdinalIgnoreCase))
    {
        if (!current.IsAdmin) return Results.Forbid();
        var userEl = await sftpGo.GetUserByAdminAsync(username.Trim(), ct);
        if (userEl is null) return Results.NotFound(new { error = "Пользователь не найден." });
        targetUser = BuildUserSessionInfo(username.Trim(), userEl.Value);
    }

    var webUrl = ResolvePublicWebUrl(ctx, config);
    var webDav = string.IsNullOrWhiteSpace(config.PublicWebDavUrl) ? webUrl : config.PublicWebDavUrl;
    var sftpHost = string.IsNullOrWhiteSpace(config.PublicSftpHost) ? new Uri(webUrl).Host : config.PublicSftpHost;
    var sftpPort = config.PublicSftpPort > 0 ? config.PublicSftpPort : 2022;
    var lanHost = ResolveLanHost(config);
    var listenUri = new Uri(config.ListenUrl);
    var lanWebUrl = string.IsNullOrWhiteSpace(lanHost) ? null : $"http://{lanHost}:{listenUri.Port}";

    var connectUrl = $"auracloud://connect?name={Uri.EscapeDataString("AuraCloud")}" +
                     $"&web={Uri.EscapeDataString(webUrl)}" +
                     $"&webdav={Uri.EscapeDataString(webDav)}" +
                     $"&sftp={Uri.EscapeDataString(sftpHost)}" +
                     $"&port={sftpPort}" +
                     $"&user={Uri.EscapeDataString(targetUser.Username)}" +
                     (string.IsNullOrWhiteSpace(lanHost) ? "" : $"&lan={Uri.EscapeDataString(lanHost)}&lanweb={Uri.EscapeDataString(lanWebUrl!)}");

    var qr = QrCode.EncodeText(connectUrl, QrCode.Ecc.Medium);
    var qrSvg = qr.ToSvgString(2);

    var profileJson = JsonSerializer.Serialize(new
    {
        format = "auracloud-profile-v1",
        name = "AuraCloud",
        webUrl,
        webDavUrl = webDav,
        sftpHost,
        sftpPort,
        lanHost,
        lanWebUrl,
        username = targetUser.Username
    }, new JsonSerializerOptions { WriteIndented = true });

    var mounts = BuildUserMounts(targetUser);
    var (_, _, disks) = BuildMultiDiskStats(mounts.Select(m => (m.MappedPath, m.Name)));

    return Results.Ok(new
    {
        connectUrl,
        qrSvg,
        profileJson,
        webUrl,
        webDavUrl = webDav,
        sftpHost,
        sftpPort,
        lanHost,
        lanWebUrl,
        username = targetUser.Username,
        mounts,
        disks
    });
});

// --- Admin ---
app.MapGet("/api/admin/users", async (HttpContext ctx, SftpGoClient sftpGo, CloudDataService cloudData, CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var rawUsers = await sftpGo.ListUsersAsync(ct);
    var result = new List<object>();

    if (rawUsers.ValueKind == JsonValueKind.Array)
    {
        foreach (var u in rawUsers.EnumerateArray())
        {
            var uname = u.GetProperty("username").GetString() ?? "";
            var status = u.TryGetProperty("status", out var st) ? st.GetInt32() : 1;
            var homeDir = u.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? "" : "";
            var quotaSize = u.TryGetProperty("quota_size", out var qs) ? qs.GetInt64() : 0;
            var usedQuota = u.TryGetProperty("used_quota_size", out var uqs) ? uqs.GetInt64() : 0;
            var desc = u.TryGetProperty("description", out var ds) ? ds.GetString() : null;
            var perms = new List<string>();
            if (u.TryGetProperty("permissions", out var po) && po.TryGetProperty("/", out var pa) && pa.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pa.EnumerateArray())
                    if (p.GetString() is string ps) perms.Add(ps);
            }

            var vStat = await cloudData.GetAdminVaultStatusAsync(uname, ct);

            result.Add(new
            {
                username = uname,
                status,
                homeDir,
                virtualFolders = ParseVirtualFolders(u),
                quotaSize,
                quotaGb = quotaSize > 0 ? Math.Round(quotaSize / (1024d * 1024d * 1024d), 2) : 0,
                usedQuotaSize = usedQuota,
                permissions = perms,
                permissionPreset = PresetFromPermissions(perms),
                isPortalAdmin = IsPortalAdmin(uname),
                description = desc,
                hasVault = vStat.HasVault,
                hasRecoveryKey = vStat.HasRecoveryKey,
                vaultRevision = vStat.Revision
            });
        }
    }

    return Results.Ok(new { users = result });
});

app.MapPost("/api/admin/users", async (
    AdminCreateUserRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var uname = req.Username.Trim();
    if (string.IsNullOrWhiteSpace(uname) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest(new { error = "Укажите имя пользователя и пароль." });

    SyncStorageRootFromDiskIfChanged();
    var homeDir = string.IsNullOrWhiteSpace(req.HomeDir)
        ? Path.Combine(config.StorageRoot, uname)
        : req.HomeDir.Trim();
    Directory.CreateDirectory(homeDir);

    var perms = PermissionsFromPreset(req.PermissionPreset);
    var quotaBytes = req.QuotaGb > 0 ? req.QuotaGb * 1024L * 1024L * 1024L : 0L;

    List<Dictionary<string, object>> vfPayload;
    try
    {
        vfPayload = await sftpGo.EnsureVirtualFoldersPayloadAsync(req.VirtualFolders, ct);
    }
    catch (Exception ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    var payload = new Dictionary<string, object?>
    {
        ["username"] = uname,
        ["password"] = req.Password,
        ["status"] = 1,
        ["home_dir"] = homeDir,
        ["quota_size"] = quotaBytes,
        ["description"] = req.Description ?? "",
        ["permissions"] = new Dictionary<string, List<string>> { ["/"] = perms },
        ["virtual_folders"] = vfPayload
    };

    var (ok, err) = await sftpGo.CreateUserAsync(payload, ct);
    if (!ok) return Results.BadRequest(new { error = err ?? "Не удалось создать пользователя." });

    if (req.IsPortalAdmin && !IsPortalAdmin(uname))
    {
        config.AdminUsers.Add(uname);
        await SaveConfigAsync(config);
    }

    if (!string.IsNullOrWhiteSpace(req.VaultMasterPassword))
    {
        var (vOk, vErr, _) = await cloudData.AdminSetVaultMasterPasswordAsync(uname, req.VaultMasterPassword, ct);
        if (!vOk) return Results.BadRequest(new { error = vErr });
    }

    return Results.Ok(new { ok = true, username = uname });
});

app.MapPut("/api/admin/users/{username}", async (
    string username,
    AdminUpdateUserRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var existing = await sftpGo.GetUserByAdminAsync(username, ct);
    if (existing is null)
        return Results.NotFound(new { error = "Пользователь не найден." });

    // Prevent locking yourself out of portal admin
    if (string.Equals(username, current.Username, StringComparison.OrdinalIgnoreCase) && !req.IsPortalAdmin)
        return Results.BadRequest(new { error = "Нельзя снять права администратора с самого себя." });

    var targetUsername = username;
    var requestedNew = req.NewUsername?.Trim();
    if (!string.IsNullOrWhiteSpace(requestedNew) && !string.Equals(requestedNew, username, StringComparison.Ordinal))
    {
        var collision = await sftpGo.GetUserByAdminAsync(requestedNew, ct);
        if (collision is not null && !string.Equals(requestedNew, username, StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = $"Пользователь «{requestedNew}» уже существует." });

        var (renOk, renErr) = await sftpGo.RenameUserPreservingPasswordAsync(username, requestedNew, ct);
        if (!renOk)
            return Results.BadRequest(new { error = renErr ?? "Не удалось переименовать пользователя." });

        if (config.AdminUsers.RemoveAll(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            config.AdminUsers.Add(requestedNew);
            await SaveConfigAsync(config);
        }
        targetUsername = requestedNew;
        sessions.RenameSessionUser(username, targetUsername);
        await cloudData.RenameUserDataAsync(username, targetUsername, ct);
    }

    var curHome = existing.Value.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? config.StorageRoot : config.StorageRoot;
    var homeDir = string.IsNullOrWhiteSpace(req.HomeDir) ? curHome : req.HomeDir.Trim();
    Directory.CreateDirectory(homeDir);

    var perms = PermissionsFromPreset(req.PermissionPreset);
    var quotaBytes = req.QuotaGb > 0 ? req.QuotaGb * 1024L * 1024L * 1024L : 0L;

    var payload = new Dictionary<string, object?>
    {
        ["username"] = targetUsername,
        ["status"] = req.Status == 0 ? 0 : 1,
        ["home_dir"] = homeDir,
        ["quota_size"] = quotaBytes,
        ["description"] = req.Description ?? "",
        ["permissions"] = new Dictionary<string, List<string>> { ["/"] = perms }
    };
    if (req.VirtualFolders is not null)
    {
        try
        {
            payload["virtual_folders"] = await sftpGo.EnsureVirtualFoldersPayloadAsync(req.VirtualFolders, ct);
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    }
    if (!string.IsNullOrEmpty(req.Password))
        payload["password"] = req.Password;

    var (ok, err) = await sftpGo.UpdateUserAsync(targetUsername, payload, ct);
    if (!ok) return Results.BadRequest(new { error = err ?? "Не удалось обновить пользователя." });

    if (req.IsPortalAdmin && !IsPortalAdmin(targetUsername))
    {
        config.AdminUsers.Add(targetUsername);
        await SaveConfigAsync(config);
    }
    else if (!req.IsPortalAdmin && IsPortalAdmin(targetUsername))
    {
        config.AdminUsers.RemoveAll(u => string.Equals(u, targetUsername, StringComparison.OrdinalIgnoreCase));
        await SaveConfigAsync(config);
    }

    if (!string.IsNullOrWhiteSpace(req.VaultMasterPassword))
    {
        var (vOk, vErr, _) = await cloudData.AdminSetVaultMasterPasswordAsync(targetUsername, req.VaultMasterPassword, ct);
        if (!vOk) return Results.BadRequest(new { error = vErr });
    }

    return Results.Ok(new { ok = true, username = targetUsername });
});

app.MapPost("/api/admin/users/{username}/vault-master-password", async (
    string username,
    AdminVaultMasterPasswordRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var existing = await sftpGo.GetUserByAdminAsync(username, ct);
    if (existing is null)
        return Results.NotFound(new { error = "Пользователь не найден." });

    var (ok, err, rev) = await cloudData.AdminSetVaultMasterPasswordAsync(username, req.NewMasterPassword, ct);
    if (!ok) return Results.BadRequest(new { error = err });

    return Results.Ok(new { ok = true, revision = rev });
});

app.MapDelete("/api/admin/users/{username}/vault", async (
    string username,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CloudDataService cloudData,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var existing = await sftpGo.GetUserByAdminAsync(username, ct);
    if (existing is null)
        return Results.NotFound(new { error = "Пользователь не найден." });

    await cloudData.ResetVaultStateAsync(username, ct);
    return Results.Ok(new { ok = true });
});

app.MapDelete("/api/admin/users/{username}", async (
    string username,
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    if (string.Equals(username, current.Username, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Нельзя удалить текущую активную учётную запись." });

    var (ok, err) = await sftpGo.DeleteUserAsync(username, ct);
    if (!ok) return Results.BadRequest(new { error = err ?? "Не удалось удалить пользователя." });

    sessions.RemoveUserSessions(username);
    if (config.AdminUsers.RemoveAll(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase)) > 0)
        await SaveConfigAsync(config);

    return Results.Ok(new { ok = true });
});

app.MapGet("/api/admin/activity", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    SyncStorageRootFromDiskIfChanged();
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var connections = await sftpGo.GetConnectionsAsync(ct);
    var defender = await sftpGo.GetDefenderHostsAsync(ct, onlyBanned: true);
    var sftpHealthy = await sftpGo.CheckHealthAsync(ct);

    var diskLocations = new List<(string Path, string MountName)> { (config.StorageRoot, "Корень") };
    try
    {
        var rawUsers = await sftpGo.ListUsersAsync(ct);
        if (rawUsers.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in rawUsers.EnumerateArray())
            {
                var uname = u.TryGetProperty("username", out var un) ? un.GetString() ?? "" : "";
                var hdir = u.TryGetProperty("home_dir", out var hd) ? hd.GetString() : null;
                if (!string.IsNullOrWhiteSpace(hdir))
                    diskLocations.Add((hdir, uname));
                foreach (var vf in ParseVirtualFolders(u))
                    diskLocations.Add((vf.MappedPath, vf.VirtualPath.TrimStart('/')));
            }
        }
    }
    catch { }

    var (diskTotal, diskFree, disks) = BuildMultiDiskStats(diskLocations);

    return Results.Ok(new
    {
        sftpGoHealthy = sftpHealthy,
        serverVersion = UpdateService.CurrentVersion,
        storageRoot = config.StorageRoot,
        diskTotalBytes = diskTotal,
        diskFreeBytes = diskFree,
        disks,
        connections,
        defender
    });
});

app.MapGet("/api/admin/storage/browse", async (
    string? path,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var drives = DriveInfo.GetDrives()
        .Where(d => d.IsReady)
        .Select(d =>
        {
            var vol = "";
            try { vol = d.VolumeLabel; } catch { }
            var label = string.IsNullOrWhiteSpace(vol) ? d.Name.TrimEnd('\\') : $"{d.Name.TrimEnd('\\')} ({vol})";
            return new ServerDriveDto(d.RootDirectory.FullName, label, d.DriveType.ToString(), d.TotalSize, d.AvailableFreeSpace);
        })
        .ToList();

    var target = string.IsNullOrWhiteSpace(path)
        ? (Directory.Exists(config.StorageRoot) ? config.StorageRoot : drives.FirstOrDefault()?.Root ?? @"C:\")
        : path.Trim();

    try
    {
        target = Path.GetFullPath(target);
    }
    catch
    {
        return Results.BadRequest(new { error = "Некорректный путь." });
    }

    if (!Directory.Exists(target))
        return Results.NotFound(new { error = $"Каталог «{target}» не найден." });

    var parent = Directory.GetParent(target)?.FullName;
    var dirs = new List<ServerBrowseDirDto>();
    try
    {
        foreach (var dir in Directory.EnumerateDirectories(target).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
        {
            var name = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(name)) continue;
            if (name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("$WinREAgent", StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                var attr = File.GetAttributes(dir);
                if (attr.HasFlag(FileAttributes.System) && attr.HasFlag(FileAttributes.Hidden))
                    continue;
            }
            catch { continue; }
            dirs.Add(new ServerBrowseDirDto(name, dir));
        }
    }
    catch (UnauthorizedAccessException)
    {
        return Results.BadRequest(new { error = $"Нет доступа к каталогу «{target}»." });
    }

    return Results.Ok(new
    {
        drives,
        currentPath = target,
        parentPath = parent,
        directories = dirs
    });
});

static (bool Ok, string Normalized, string? Error) NormalizeAndEnsureDirectory(string rawPath)
{
    string normalized;
    try
    {
        normalized = Path.GetFullPath(rawPath.Trim());
        var rootAnchor = Path.GetPathRoot(normalized);
        if (!string.Equals(normalized, rootAnchor, StringComparison.OrdinalIgnoreCase))
            normalized = normalized.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }
    catch
    {
        return (false, "", "Некорректный путь к папке или диску.");
    }

    try
    {
        var driveRoot = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(driveRoot) || !new DriveInfo(driveRoot).IsReady)
            return (false, "", $"Диск «{driveRoot ?? normalized}» недоступен.");
        Directory.CreateDirectory(normalized);
        return (true, normalized, null);
    }
    catch (Exception ex)
    {
        return (false, "", $"Не удалось открыть/создать папку: {ex.Message}");
    }
}

app.MapPost("/api/admin/storage/root", async (
    UpdateStorageRootRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    if (string.IsNullOrWhiteSpace(req.StorageRoot))
        return Results.BadRequest(new { error = "Укажите путь к папке или диску." });

    var (okDir, normalized, dirErr) = NormalizeAndEnsureDirectory(req.StorageRoot);
    if (!okDir)
        return Results.BadRequest(new { error = dirErr });

    config.StorageRoot = normalized;
    await SaveConfigAsync(config);

    var mode = (req.Mode ?? "direct").Trim().ToLowerInvariant();
    int updatedUsers = 0;

    if (mode is "direct" or "subfolders")
    {
        var list = await sftpGo.ListUsersAsync(ct);
        if (list.ValueKind == JsonValueKind.Array)
        {
            var targetUname = string.IsNullOrWhiteSpace(req.TargetUsername) ? current.Username : req.TargetUsername.Trim();
            foreach (var u in list.EnumerateArray())
            {
                var uname = u.TryGetProperty("username", out var un) ? un.GetString() : null;
                if (string.IsNullOrWhiteSpace(uname)) continue;

                if (mode == "direct" && !string.Equals(uname, targetUname, StringComparison.OrdinalIgnoreCase))
                    continue;

                var newHome = mode == "direct" ? normalized : Path.Combine(normalized, uname);
                Directory.CreateDirectory(newHome);

                var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(u.GetRawText()) ?? new();
                dict["home_dir"] = newHome;
                var (ok, err) = await sftpGo.UpdateUserAsync(uname, dict, ct);
                if (!ok)
                    return Results.BadRequest(new { error = $"Корень обновлён, но ошибка при обновлении пользователя {uname}: {err}" });
                updatedUsers++;
            }
        }
        sftpGo.InvalidateUserCache();
    }

    long dt = 0, df = 0;
    try
    {
        var di = new DriveInfo(Path.GetPathRoot(normalized)!);
        if (di.IsReady) { dt = di.TotalSize; df = di.AvailableFreeSpace; }
    }
    catch { }

    return Results.Ok(new
    {
        ok = true,
        storageRoot = config.StorageRoot,
        updatedUsers,
        diskTotalBytes = dt,
        diskFreeBytes = df
    });
});

app.MapPost("/api/admin/storage/user-folders", async (
    UpdateUserFoldersRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    if (!string.IsNullOrWhiteSpace(req.DefaultStorageRoot))
    {
        var (okDefault, normDefault, errDefault) = NormalizeAndEnsureDirectory(req.DefaultStorageRoot);
        if (!okDefault)
            return Results.BadRequest(new { error = errDefault });
        config.StorageRoot = normDefault;
        await SaveConfigAsync(config);
    }

    var byName = (req.Assignments ?? new List<UserFolderAssignment>())
        .Where(a => !string.IsNullOrWhiteSpace(a.Username))
        .ToDictionary(a => a.Username.Trim(), a => a, StringComparer.OrdinalIgnoreCase);

    int updatedUsers = 0;
    var allLocations = new List<(string Path, string MountName)> { (config.StorageRoot, "Корень") };
    if (byName.Count > 0)
    {
        var list = await sftpGo.ListUsersAsync(ct);
        if (list.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in list.EnumerateArray())
            {
                var uname = u.TryGetProperty("username", out var un) ? un.GetString() : null;
                if (string.IsNullOrWhiteSpace(uname) || !byName.TryGetValue(uname, out var assign))
                    continue;

                var rawTarget = assign.HomeDir?.Trim() ?? "";
                var candidate = string.IsNullOrWhiteSpace(rawTarget)
                    ? Path.Combine(config.StorageRoot, uname)
                    : rawTarget;

                var (okUserDir, normUserDir, errUserDir) = NormalizeAndEnsureDirectory(candidate);
                if (!okUserDir)
                    return Results.BadRequest(new { error = $"Пользователь «{uname}»: {errUserDir}" });

                allLocations.Add((normUserDir, uname));
                if (assign.VirtualFolders is not null)
                {
                    foreach (var vf in assign.VirtualFolders)
                        allLocations.Add((vf.MappedPath, vf.VirtualPath.TrimStart('/')));
                }

                var curHome = u.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? "" : "";
                var homeChanged = !string.Equals(curHome.TrimEnd('\\', '/'), normUserDir.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
                var curVfs = ParseVirtualFolders(u);
                var vfsChanged = assign.VirtualFolders is not null && !AreVirtualFoldersEqual(curVfs, assign.VirtualFolders);

                if (!homeChanged && !vfsChanged)
                    continue;

                var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(u.GetRawText()) ?? new();
                dict["home_dir"] = normUserDir;
                if (assign.VirtualFolders is not null)
                {
                    try
                    {
                        dict["virtual_folders"] = await sftpGo.EnsureVirtualFoldersPayloadAsync(assign.VirtualFolders, ct);
                    }
                    catch (Exception ex)
                    {
                        return Results.BadRequest(new { error = $"Пользователь «{uname}»: {ex.Message}" });
                    }
                }
                var (ok, err) = await sftpGo.UpdateUserAsync(uname, dict, ct);
                if (!ok)
                    return Results.BadRequest(new { error = $"Ошибка при обновлении «{uname}»: {err}" });
                updatedUsers++;
            }
        }
        sftpGo.InvalidateUserCache();
    }

    var (dt, df, disks) = BuildMultiDiskStats(allLocations);

    return Results.Ok(new
    {
        ok = true,
        storageRoot = config.StorageRoot,
        updatedUsers,
        diskTotalBytes = dt,
        diskFreeBytes = df,
        disks
    });
});

static bool AreVirtualFoldersEqual(List<VirtualFolderDto> a, List<VirtualFolderDto> b)
{
    if (a.Count != b.Count) return false;
    var normA = a.Select(x => $"{x.VirtualPath.Trim('/').ToLowerInvariant()}={x.MappedPath.TrimEnd('\\', '/').ToLowerInvariant()}").OrderBy(x => x).ToList();
    var normB = b.Select(x => $"{x.VirtualPath.Trim('/').ToLowerInvariant()}={x.MappedPath.TrimEnd('\\', '/').ToLowerInvariant()}").OrderBy(x => x).ToList();
    return normA.SequenceEqual(normB);
}

app.MapDelete("/api/admin/defender/{ip}", async (
    string ip,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var ok = await sftpGo.UnbanDefenderHostAsync(ip, ct);
    return ok ? Results.Ok(new { ok = true }) : Results.NotFound(new { error = "Хост не найден в списке Defender." });
});

app.MapGet("/api/admin/updates/check", async (HttpContext ctx, SftpGoClient sftpGo, UpdateService updates, CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var res = await updates.CheckAsync(ct);
    return Results.Ok(res);
});

app.MapPost("/api/admin/updates/apply", async (HttpContext ctx, SftpGoClient sftpGo, UpdateService updates, CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var (started, message) = updates.TriggerServerUpdate();
    return started
        ? Results.Ok(new { started, message })
        : Results.BadRequest(new { started, error = message });
});

if (Directory.Exists(wwwroot))
{
    var fallbackProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(wwwroot);
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = fallbackProvider });
}

app.Run();

public sealed record DownloadZipRequest(List<string> Paths);
public sealed record ShareUnlockRequest(string Password);
public sealed record PublicShareZipRequest(int? RootIndex, string? SubPath, List<string>? Items, string? Token);
