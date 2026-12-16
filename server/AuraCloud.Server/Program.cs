using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraCloud.Server.Models;
using AuraCloud.Server.Services;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Net.Codecrete.QrCodeGenerator;

var configPath = ResolveConfigPath(args);
var config = LoadOrCreateConfig(configPath);
var configLock = new SemaphoreSlim(1, 1);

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
builder.Services.AddSingleton<SessionService>();
builder.Services.AddSingleton<SftpGoClient>();
builder.Services.AddSingleton<UpdateService>();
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

    if (string.IsNullOrWhiteSpace(cfg.SessionSecret))
    {
        cfg.SessionSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        if (File.Exists(path))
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

async Task<(SessionData? Session, UserSessionInfo? User)> RequireUserAsync(HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct)
{
    var sessionSvc = ctx.RequestServices.GetRequiredService<SessionService>();
    if (!ctx.Request.Cookies.TryGetValue(SessionService.CookieName, out var cookie))
        return (null, null);

    var session = sessionSvc.ValidateCookie(cookie);
    if (session is null)
        return (null, null);

    var userEl = await sftpGo.GetUserByAdminAsync(session.Username, ct);
    if (userEl is null)
        return (null, null);

    var user = userEl.Value;
    if (user.TryGetProperty("status", out var st) && st.GetInt32() != 1)
        return (null, null);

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

    var info = new UserSessionInfo(
        session.Username,
        IsPortalAdmin(session.Username),
        homeDir,
        perms,
        quotaSize,
        usedQuotaSize,
        desc);

    return (session, info);
}

static bool HasPermission(UserSessionInfo user, string required)
{
    if (user.RootPermissions.Contains("*", StringComparer.OrdinalIgnoreCase))
        return true;
    return user.RootPermissions.Contains(required, StringComparer.OrdinalIgnoreCase);
}

static string ResolveUserPath(string homeDir, string? virtualPath)
{
    var fullHome = Path.GetFullPath(homeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var rel = (virtualPath ?? "/").Replace('\\', '/').Trim();
    if (string.IsNullOrEmpty(rel) || rel == "/")
        return fullHome;

    var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
    foreach (var seg in segments)
    {
        if (seg is "." or "..")
            throw new UnauthorizedAccessException("Недопустимый путь.");
    }

    var combined = Path.GetFullPath(Path.Combine(new[] { fullHome }.Concat(segments).ToArray()));
    if (!string.Equals(combined, fullHome, StringComparison.OrdinalIgnoreCase) &&
        !combined.StartsWith(fullHome + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
    {
        throw new UnauthorizedAccessException("Выход за пределы домашней папки запрещён.");
    }

    return combined;
}

static string ToVirtualPath(string homeDir, string fullPath)
{
    var fullHome = Path.GetFullPath(homeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var target = Path.GetFullPath(fullPath);
    if (string.Equals(target, fullHome, StringComparison.OrdinalIgnoreCase))
        return "/";
    var rel = Path.GetRelativePath(fullHome, target).Replace('\\', '/');
    return "/" + rel.TrimStart('/');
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
    var stack = new Stack<string>();
    stack.Push(dir);
    while (stack.Count > 0 && count < maxFiles)
    {
        var cur = stack.Pop();
        try
        {
            foreach (var f in Directory.EnumerateFiles(cur))
            {
                total += new FileInfo(f).Length;
                if (++count >= maxFiles) break;
            }
            foreach (var d in Directory.EnumerateDirectories(cur))
                stack.Push(d);
        }
        catch { }
    }
    return total;
}

static string? ResolveLanHost(ServerConfig cfg)
{
    if (!string.IsNullOrWhiteSpace(cfg.LocalLanHost))
        return cfg.LocalLanHost.Trim();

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
                name.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("HomeProxy", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("sing-box", StringComparison.OrdinalIgnoreCase) ||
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
    if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest(new { error = "Укажите логин и пароль." });

    var rawUser = req.Username.Trim();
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
    var isHttps = ctx.Request.IsHttps ||
                  string.Equals(ctx.Request.Headers["X-Forwarded-Proto"].FirstOrDefault(), "https", StringComparison.OrdinalIgnoreCase);

    ctx.Response.Cookies.Append(SessionService.CookieName, cookieToken, new CookieOptions
    {
        HttpOnly = true,
        Secure = isHttps,
        SameSite = SameSiteMode.Lax,
        Expires = DateTimeOffset.UtcNow.AddDays(7),
        Path = "/"
    });

    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    // Above reads incoming cookie which isn't on ctx.Request yet; fetch directly:
    var userEl = await sftpGo.GetUserByAdminAsync(canonicalUser, ct);
    if (userEl is null)
        return Results.Json(new { error = "Пользователь не найден." }, statusCode: 401);

    var u = userEl.Value;
    var homeDir = u.TryGetProperty("home_dir", out var hd) ? hd.GetString() ?? config.StorageRoot : config.StorageRoot;
    var quotaSize = u.TryGetProperty("quota_size", out var qs) ? qs.GetInt64() : 0;
    var usedQuota = u.TryGetProperty("used_quota_size", out var uqs) ? uqs.GetInt64() : 0;
    var desc = u.TryGetProperty("description", out var ds) ? ds.GetString() : null;
    var perms = new List<string>();
    if (u.TryGetProperty("permissions", out var po) && po.TryGetProperty("/", out var pa) && pa.ValueKind == JsonValueKind.Array)
    {
        foreach (var p in pa.EnumerateArray())
            if (p.GetString() is string ps) perms.Add(ps);
    }

    return Results.Ok(new
    {
        user = new UserSessionInfo(canonicalUser, IsPortalAdmin(canonicalUser), homeDir, perms, quotaSize, usedQuota, desc)
    });
});

app.MapPost("/api/auth/logout", (HttpContext ctx, SessionService sessions) =>
{
    if (ctx.Request.Cookies.TryGetValue(SessionService.CookieName, out var cookie))
        sessions.RemoveSession(cookie);
    ctx.Response.Cookies.Delete(SessionService.CookieName, new CookieOptions { Path = "/" });
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/auth/me", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

    return Results.Ok(new
    {
        user,
        endpoints = new
        {
            webUrl = ResolvePublicWebUrl(ctx, config),
            webDavUrl = config.PublicWebDavUrl,
            sftpHost = config.PublicSftpHost,
            sftpPort = config.PublicSftpPort
        },
        version = UpdateService.CurrentVersion
    });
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
        targetDir = ResolveUserPath(user.HomeDir, path);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    if (!Directory.Exists(targetDir))
        return Results.NotFound(new { error = "Папка не найдена." });

    var items = new List<FileEntryDto>();
    var query = q?.Trim();

    if (recursive == true && !string.IsNullOrWhiteSpace(query))
    {
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
        foreach (var entry in Directory.EnumerateFileSystemEntries(targetDir, "*", opts))
        {
            var name = Path.GetFileName(entry);
            if (!name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var isDir = Directory.Exists(entry);
            long size = isDir ? 0 : new FileInfo(entry).Length;
            var mod = isDir ? Directory.GetLastWriteTimeUtc(entry) : File.GetLastWriteTimeUtc(entry);
            items.Add(new FileEntryDto(
                name,
                ToVirtualPath(user.HomeDir, entry),
                isDir,
                size,
                new DateTimeOffset(mod, TimeSpan.Zero),
                isDir ? "inode/directory" : DetectMime(name),
                DetectCategory(name, isDir)));
            if (items.Count >= 400) break;
        }
    }
    else
    {
        var dirInfo = new DirectoryInfo(targetDir);
        foreach (var d in dirInfo.EnumerateDirectories())
        {
            if ((d.Attributes & FileAttributes.System) != 0) continue;
            if (!string.IsNullOrWhiteSpace(query) && !d.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new FileEntryDto(
                d.Name,
                ToVirtualPath(user.HomeDir, d.FullName),
                true,
                0,
                new DateTimeOffset(d.LastWriteTimeUtc, TimeSpan.Zero),
                "inode/directory",
                "folder"));
        }

        foreach (var f in dirInfo.EnumerateFiles())
        {
            if ((f.Attributes & FileAttributes.System) != 0) continue;
            if (!string.IsNullOrWhiteSpace(query) && !f.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            items.Add(new FileEntryDto(
                f.Name,
                ToVirtualPath(user.HomeDir, f.FullName),
                false,
                f.Length,
                new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero),
                DetectMime(f.Name),
                DetectCategory(f.Name, false)));
        }
    }

    var sorted = items
        .OrderByDescending(i => i.IsDir)
        .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        .ToList();

    return Results.Ok(new
    {
        currentPath = ToVirtualPath(user.HomeDir, targetDir),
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
        var target = ResolveUserPath(user.HomeDir, req.Path);
        Directory.CreateDirectory(target);
        return Results.Ok(new { ok = true, path = ToVirtualPath(user.HomeDir, target) });
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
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
        baseDir = ResolveUserPath(user.HomeDir, path);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    Directory.CreateDirectory(baseDir);

    if (!ctx.Request.HasFormContentType)
        return Results.BadRequest(new { error = "Ожидается multipart/form-data." });

    var form = await ctx.Request.ReadFormAsync(ct);
    var relPaths = form["relativePath"].ToArray();
    var uploaded = new List<string>();
    var canOverwrite = HasPermission(user, "overwrite");

    for (int i = 0; i < form.Files.Count; i++)
    {
        var file = form.Files[i];
        var relName = i < relPaths.Length && !string.IsNullOrWhiteSpace(relPaths[i])
            ? relPaths[i]!
            : file.FileName;

        var safeRel = relName.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrWhiteSpace(safeRel)) continue;

        string destPath;
        try
        {
            var virtualTarget = ToVirtualPath(user.HomeDir, baseDir).TrimEnd('/') + "/" + safeRel;
            destPath = ResolveUserPath(user.HomeDir, virtualTarget);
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

        await using (var fs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            await file.CopyToAsync(fs, ct);
        }

        uploaded.Add(ToVirtualPath(user.HomeDir, destPath));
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
        target = ResolveUserPath(user.HomeDir, path);
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    if (!File.Exists(target))
        return Results.NotFound(new { error = "Файл не найден." });

    var fileName = Path.GetFileName(target);
    var mime = DetectMime(fileName);
    return Results.File(
        target,
        contentType: mime,
        fileDownloadName: inline == true ? null : fileName,
        enableRangeProcessing: true);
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

    if (req.Paths is null || req.Paths.Count == 0)
        return Results.BadRequest(new { error = "Не выбраны файлы для архивации." });

    var resolved = new List<string>();
    try
    {
        foreach (var p in req.Paths)
        {
            var full = ResolveUserPath(user.HomeDir, p);
            if (File.Exists(full) || Directory.Exists(full))
                resolved.Add(full);
        }
    }
    catch (UnauthorizedAccessException ex)
    {
        return Results.BadRequest(new { error = ex.Message });
    }

    if (resolved.Count == 0)
        return Results.NotFound(new { error = "Выбранные объекты не найдены." });

    ctx.Response.ContentType = "application/zip";
    ctx.Response.Headers.ContentDisposition = "attachment; filename=\"auracloud-archive.zip\"";

    using var archive = new ZipArchive(ctx.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
    foreach (var full in resolved)
    {
        if (File.Exists(full))
        {
            var entry = archive.CreateEntry(Path.GetFileName(full), CompressionLevel.Fastest);
            await using var es = entry.Open();
            await using var fs = File.OpenRead(full);
            await fs.CopyToAsync(es, ct);
        }
        else if (Directory.Exists(full))
        {
            var rootName = Path.GetFileName(full);
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(full, file).Replace('\\', '/');
                var entry = archive.CreateEntry($"{rootName}/{rel}", CompressionLevel.Fastest);
                await using var es = entry.Open();
                await using var fs = File.OpenRead(file);
                await fs.CopyToAsync(es, ct);
            }
        }
    }

    return Results.Empty;
});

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
        var from = ResolveUserPath(user.HomeDir, req.FromPath);
        var to = ResolveUserPath(user.HomeDir, req.ToPath);

        if (string.Equals(from, Path.GetFullPath(user.HomeDir), StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "Нельзя переименовать корневую папку." });

        var destParent = Path.GetDirectoryName(to);
        if (!string.IsNullOrEmpty(destParent))
            Directory.CreateDirectory(destParent);

        if (File.Exists(from))
            File.Move(from, to, overwrite: false);
        else if (Directory.Exists(from))
            Directory.Move(from, to);
        else
            return Results.NotFound(new { error = "Объект не найден." });

        return Results.Ok(new { ok = true, path = ToVirtualPath(user.HomeDir, to) });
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
        var from = ResolveUserPath(user.HomeDir, req.FromPath);
        var to = ResolveUserPath(user.HomeDir, req.ToPath);
        var destParent = Path.GetDirectoryName(to);
        if (!string.IsNullOrEmpty(destParent))
            Directory.CreateDirectory(destParent);

        if (File.Exists(from))
            File.Copy(from, to, overwrite: HasPermission(user, "overwrite"));
        else if (Directory.Exists(from))
            CopyDirectoryRecursive(from, to);
        else
            return Results.NotFound(new { error = "Объект не найден." });

        return Results.Ok(new { ok = true, path = ToVirtualPath(user.HomeDir, to) });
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
        var target = ResolveUserPath(user.HomeDir, path);
        if (string.Equals(target, Path.GetFullPath(user.HomeDir), StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "Нельзя удалить корневую папку." });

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

    long diskTotal = 0;
    long diskFree = 0;
    try
    {
        var root = Path.GetPathRoot(Path.GetFullPath(user.HomeDir));
        if (!string.IsNullOrEmpty(root))
        {
            var di = new DriveInfo(root);
            if (di.IsReady)
            {
                diskTotal = di.TotalSize;
                diskFree = di.AvailableFreeSpace;
            }
        }
    }
    catch { }

    long usedBytes = user.UsedQuotaSize > 0 ? user.UsedQuotaSize : ComputeDirSize(user.HomeDir, 2000);
    return Results.Ok(new
    {
        quotaSize = user.QuotaSize,
        usedBytes,
        diskTotalBytes = diskTotal,
        diskFreeBytes = diskFree,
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

// --- Device Quick-Connect ---
app.MapGet("/api/device/profile", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, user) = await RequireUserAsync(ctx, sftpGo, ct);
    if (user is null) return Results.Unauthorized();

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
                     $"&user={Uri.EscapeDataString(user.Username)}" +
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
        username = user.Username
    }, new JsonSerializerOptions { WriteIndented = true });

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
        username = user.Username
    });
});

// --- Admin ---
app.MapGet("/api/admin/users", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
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

            result.Add(new
            {
                username = uname,
                status,
                homeDir,
                quotaSize,
                quotaGb = quotaSize > 0 ? Math.Round(quotaSize / (1024d * 1024d * 1024d), 2) : 0,
                usedQuotaSize = usedQuota,
                permissions = perms,
                permissionPreset = PresetFromPermissions(perms),
                isPortalAdmin = IsPortalAdmin(uname),
                description = desc
            });
        }
    }

    return Results.Ok(new { users = result });
});

app.MapPost("/api/admin/users", async (
    AdminCreateUserRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var uname = req.Username.Trim();
    if (string.IsNullOrWhiteSpace(uname) || string.IsNullOrEmpty(req.Password))
        return Results.BadRequest(new { error = "Укажите имя пользователя и пароль." });

    var homeDir = string.IsNullOrWhiteSpace(req.HomeDir)
        ? Path.Combine(config.StorageRoot, uname)
        : req.HomeDir.Trim();
    Directory.CreateDirectory(homeDir);

    var perms = PermissionsFromPreset(req.PermissionPreset);
    var quotaBytes = req.QuotaGb > 0 ? req.QuotaGb * 1024L * 1024L * 1024L : 0L;

    var payload = new
    {
        username = uname,
        password = req.Password,
        status = 1,
        home_dir = homeDir,
        quota_size = quotaBytes,
        description = req.Description ?? "",
        permissions = new Dictionary<string, List<string>> { ["/"] = perms }
    };

    var (ok, err) = await sftpGo.CreateUserAsync(payload, ct);
    if (!ok) return Results.BadRequest(new { error = err ?? "Не удалось создать пользователя." });

    if (req.IsPortalAdmin && !IsPortalAdmin(uname))
    {
        config.AdminUsers.Add(uname);
        await SaveConfigAsync(config);
    }

    return Results.Ok(new { ok = true, username = uname });
});

app.MapPut("/api/admin/users/{username}", async (
    string username,
    AdminUpdateUserRequest req,
    HttpContext ctx,
    SftpGoClient sftpGo,
    SessionService sessions,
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

    return Results.Ok(new { ok = true, username = targetUsername });
});

app.MapDelete("/api/admin/users/{username}", async (
    string username,
    HttpContext ctx,
    SftpGoClient sftpGo,
    CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    if (string.Equals(username, current.Username, StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Нельзя удалить текущую активную учётную запись." });

    var (ok, err) = await sftpGo.DeleteUserAsync(username, ct);
    if (!ok) return Results.BadRequest(new { error = err ?? "Не удалось удалить пользователя." });

    if (config.AdminUsers.RemoveAll(u => string.Equals(u, username, StringComparison.OrdinalIgnoreCase)) > 0)
        await SaveConfigAsync(config);

    return Results.Ok(new { ok = true });
});

app.MapGet("/api/admin/activity", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    var (_, current) = await RequireUserAsync(ctx, sftpGo, ct);
    if (current is null) return Results.Unauthorized();
    if (!current.IsAdmin) return Results.Forbid();

    var connections = await sftpGo.GetConnectionsAsync(ct);
    var defender = await sftpGo.GetDefenderHostsAsync(ct, onlyBanned: true);
    var sftpHealthy = await sftpGo.CheckHealthAsync(ct);

    long diskTotal = 0;
    long diskFree = 0;
    try
    {
        var root = Path.GetPathRoot(Path.GetFullPath(config.StorageRoot));
        if (!string.IsNullOrEmpty(root))
        {
            var di = new DriveInfo(root);
            if (di.IsReady)
            {
                diskTotal = di.TotalSize;
                diskFree = di.AvailableFreeSpace;
            }
        }
    }
    catch { }

    return Results.Ok(new
    {
        sftpGoHealthy = sftpHealthy,
        serverVersion = UpdateService.CurrentVersion,
        storageRoot = config.StorageRoot,
        diskTotalBytes = diskTotal,
        diskFreeBytes = diskFree,
        connections,
        defender
    });
});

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

// --- Public share link reverse proxy to SFTPGo ---
app.Map("/web/shares/{**rest}", async (HttpContext ctx, SftpGoClient sftpGo, CancellationToken ct) =>
{
    using var resp = await sftpGo.ProxyShareRequestAsync(ctx, ct);
    ctx.Response.StatusCode = (int)resp.StatusCode;
    foreach (var h in resp.Headers)
    {
        if (!h.Key.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            ctx.Response.Headers[h.Key] = h.Value.ToArray();
    }
    foreach (var h in resp.Content.Headers)
        ctx.Response.Headers[h.Key] = h.Value.ToArray();

    await resp.Content.CopyToAsync(ctx.Response.Body, ct);
});

if (Directory.Exists(wwwroot))
{
    var fallbackProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(wwwroot);
    app.MapFallbackToFile("index.html", new StaticFileOptions { FileProvider = fallbackProvider });
}

app.Run();

public sealed record DownloadZipRequest(List<string> Paths);
