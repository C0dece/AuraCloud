using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using AuraCloud.Models;

namespace AuraCloud.Services;

/// <summary>
/// Manages rclone mount + WinFsp lifecycle cleanly without visible console windows.
/// Uses rclone's local RC HTTP endpoint for graceful unmount on exit.
/// </summary>
public sealed class RcloneMountService : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _rcHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private Process? _mountProcess;
    private int _rcPort;
    private string? _mountedDrive;
    private readonly List<string> _recentErrors = new();

    public bool IsMounted => _mountProcess is { HasExited: false } && !string.IsNullOrEmpty(_mountedDrive);
    public string? MountedDrive => IsMounted ? _mountedDrive : null;
    public string? ActiveRouteLabel { get; private set; }

    public static async Task<bool> IsTcpReachableAsync(string? host, int port, int timeoutMs = 450)
    {
        if (string.IsNullOrWhiteSpace(host) || port is < 1 or > 65535)
            return false;
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(timeoutMs);
            await client.ConnectAsync(host.Trim(), port, cts.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<string> ResolveEffectiveApiUrlAsync(AppSettings settings)
    {
        if (settings.PreferLan && !string.IsNullOrWhiteSpace(settings.LanWebUrl) &&
            Uri.TryCreate(settings.LanWebUrl, UriKind.Absolute, out var lanUri))
        {
            var port = lanUri.Port > 0 ? lanUri.Port : (lanUri.Scheme == "https" ? 443 : 80);
            if (await IsTcpReachableAsync(lanUri.Host, port))
                return settings.LanWebUrl.TrimEnd('/');
        }
        if (settings.PreferLan && !string.IsNullOrWhiteSpace(settings.LanHost) &&
            await IsTcpReachableAsync(settings.LanHost, 18090))
        {
            return $"http://{settings.LanHost.Trim()}:18090";
        }
        return settings.CloudApiUrl.Trim().TrimEnd('/');
    }

    public event Action<ConnectionState, string>? StateChanged;

    public static string? FindRcloneExe()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "rclone", "rclone.exe");
        if (File.Exists(bundled))
            return bundled;

        var sibling = Path.Combine(AppContext.BaseDirectory, "rclone.exe");
        if (File.Exists(sibling))
            return sibling;

        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in pathDirs)
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "rclone.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore invalid PATH entries.
            }
        }

        return null;
    }

    public static bool IsWinFspInstalled()
    {
        return Directory.Exists(@"C:\Program Files (x86)\WinFsp")
            || Directory.Exists(@"C:\Program Files\WinFsp");
    }

    public static List<DriveOption> GetDriveOptions(string? mountedByUs = null)
    {
        var drives = DriveInfo.GetDrives().ToDictionary(
            d => d.Name[..2].ToUpperInvariant(),
            d =>
            {
                try
                {
                    return string.IsNullOrWhiteSpace(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel;
                }
                catch
                {
                    return d.DriveType.ToString();
                }
            });

        var options = new List<DriveOption>();
        for (char c = 'Z'; c >= 'D'; c--)
        {
            var letter = $"{c}:";
            var busyByOther = drives.TryGetValue(letter, out var volLabel)
                && !string.Equals(letter, mountedByUs, StringComparison.OrdinalIgnoreCase);
            options.Add(new DriveOption(letter, busyByOther, volLabel));
        }

        return options;
    }

    public async Task MountAsync(AppSettings settings, string password, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (IsMounted)
                return;

            var rcloneExe = FindRcloneExe()
                ?? throw new InvalidOperationException("Не найден rclone.exe рядом с приложением или в PATH.");
            if (!IsWinFspInstalled())
                throw new InvalidOperationException("Не найден драйвер WinFsp. Установите WinFsp и повторите попытку.");
            if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
                throw new InvalidOperationException("Укажите логин и пароль во вкладке «Подключение».");
            if (settings.Protocol == MountProtocol.Sftp && string.IsNullOrWhiteSpace(settings.SftpHost))
                throw new InvalidOperationException("Укажите адрес SFTP-сервера во вкладке «Подключение».");
            if (settings.Protocol == MountProtocol.WebDav && string.IsNullOrWhiteSpace(settings.WebDavUrl))
                throw new InvalidOperationException("Укажите WebDAV URL во вкладке «Подключение».");

            var drive = SettingsAndSecrets.NormalizeDriveLetter(settings.DriveLetter);
            var busyDrives = DriveInfo.GetDrives().FirstOrDefault(d =>
                d.Name.StartsWith(drive, StringComparison.OrdinalIgnoreCase));
            if (busyDrives is not null)
            {
                var label = string.Empty;
                try { label = busyDrives.VolumeLabel; } catch { }
                var detail = string.IsNullOrWhiteSpace(label) ? busyDrives.DriveType.ToString() : label;
                throw new InvalidOperationException($"Буква диска {drive} уже занята ({detail}). Выберите свободную букву.");
            }

            StateChanged?.Invoke(ConnectionState.Connecting, $"Подключение диска {drive}...");

            var obscuredPass = await ObscurePasswordAsync(rcloneExe, password, ct);
            var rcPort = GetFreeLoopbackPort();
            var cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AuraCloud",
                "vfs-cache");
            Directory.CreateDirectory(cacheDir);
            var vfsMode = settings.VfsCacheMode == "full" ? "full" : "writes";

            var useLan = settings.Protocol == MountProtocol.Sftp
                && settings.PreferLan
                && !string.IsNullOrWhiteSpace(settings.LanHost)
                && await IsTcpReachableAsync(settings.LanHost, settings.SftpPort);
            var effectiveSftpHost = useLan ? settings.LanHost.Trim() : settings.SftpHost.Trim();
            ActiveRouteLabel = settings.Protocol == MountProtocol.Sftp
                ? (useLan ? $"Локальная сеть • {effectiveSftpHost}:{settings.SftpPort}" : $"Интернет • {effectiveSftpHost}:{settings.SftpPort}")
                : $"WebDAV • {settings.WebDavUrl}";

            var psi = new ProcessStartInfo
            {
                FileName = rcloneExe,
                Arguments = $"mount auracloud: {drive} --config NUL --vfs-cache-mode {vfsMode} --vfs-write-back 1s --cache-dir \"{cacheDir}\" --volname AuraCloud --rc --rc-addr 127.0.0.1:{rcPort} --rc-no-auth --dir-cache-time 30s --poll-interval 15s",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom
            };
            ApplyRcloneEnv(psi, settings, effectiveSftpHost, obscuredPass);

            _recentErrors.Clear();
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    lock (_recentErrors)
                    {
                        _recentErrors.Add(e.Data);
                        if (_recentErrors.Count > 25)
                            _recentErrors.RemoveAt(0);
                    }
                }
            };
            proc.OutputDataReceived += (_, _) => { };
            proc.Exited += (_, _) =>
            {
                if (_mountProcess == proc)
                {
                    var wasDrive = _mountedDrive;
                    _mountProcess = null;
                    _mountedDrive = null;
                    _rcPort = 0;
                    if (!string.IsNullOrEmpty(wasDrive))
                    {
                        StateChanged?.Invoke(ConnectionState.Disconnected, "Диск отключён");
                    }
                }
            };

            if (!proc.Start())
                throw new InvalidOperationException("Не удалось запустить процесс rclone.");

            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();

            _mountProcess = proc;
            _rcPort = rcPort;
            _mountedDrive = drive;

            var rootPath = $"{drive}\\";
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    var err = GetRecentErrors();
                    _mountProcess = null;
                    _mountedDrive = null;
                    _rcPort = 0;
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                        ? $"rclone завершился с кодом {proc.ExitCode}."
                        : $"Ошибка монтирования rclone: {err}");
                }

                if (Directory.Exists(rootPath))
                {
                    StateChanged?.Invoke(ConnectionState.Connected, $"Подключено ({drive})");
                    return;
                }

                await Task.Delay(250, ct);
            }

            await UnmountInternalAsync();
            throw new TimeoutException($"Диск {drive} не появился в течение 15 секунд. {GetRecentErrors()}");
        }
        catch (Exception ex)
        {
            StateChanged?.Invoke(ConnectionState.Error, ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UnmountAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await UnmountInternalAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StorageStats?> QueryStorageStatsAsync(AppSettings settings, string password, AuraCloudApiClient apiClient, CancellationToken ct = default)
    {
        var apiUrl = await ResolveEffectiveApiUrlAsync(settings);
        var apiCheck = await apiClient.CheckUserAsync(apiUrl, settings.Username, password, ct);

        if (apiCheck.Success && apiCheck.QuotaSize is > 0 && apiCheck.UsedBytes is >= 0)
        {
            var total = apiCheck.QuotaSize.Value;
            var used = apiCheck.UsedBytes.Value;
            return new StorageStats
            {
                TotalBytes = total,
                UsedBytes = used,
                FreeBytes = Math.Max(0, total - used),
                Source = "Квота пользователя (AuraCloud)",
                UserDescription = apiCheck.Description,
                ApiReachable = true
            };
        }

        if (apiCheck.Success && apiCheck.DiskTotalBytes is > 0 && apiCheck.DiskFreeBytes is >= 0)
        {
            var total = apiCheck.DiskTotalBytes.Value;
            var free = apiCheck.DiskFreeBytes.Value;
            return new StorageStats
            {
                TotalBytes = total,
                UsedBytes = Math.Max(0, total - free),
                FreeBytes = free,
                Source = "Диск сервера (AuraCloud)",
                UserDescription = apiCheck.Description,
                ApiReachable = true
            };
        }

        if (IsMounted && !string.IsNullOrEmpty(_mountedDrive) && settings.Protocol == MountProtocol.Sftp)
        {
            try
            {
                var di = new DriveInfo(_mountedDrive);
                if (di.IsReady && di.TotalSize > 0)
                {
                    var total = di.TotalSize;
                    var free = di.AvailableFreeSpace;
                    return new StorageStats
                    {
                        TotalBytes = total,
                        UsedBytes = Math.Max(0, total - free),
                        FreeBytes = free,
                        Source = $"SFTP statvfs ({_mountedDrive})",
                        UserDescription = apiCheck.Description,
                        ApiReachable = apiCheck.Success
                    };
                }
            }
            catch
            {
                // Ignore transient DriveInfo failures.
            }
        }

        return null;
    }

    private async Task UnmountInternalAsync()
    {
        var proc = _mountProcess;
        var rcPort = _rcPort;
        _mountProcess = null;
        _mountedDrive = null;
        _rcPort = 0;

        if (proc is null)
        {
            StateChanged?.Invoke(ConnectionState.Disconnected, "Отключено");
            return;
        }

        try
        {
            if (!proc.HasExited && rcPort > 0)
            {
                try
                {
                    using var emptyContent = new StringContent("{}", Encoding.UTF8, "application/json");
                    await _rcHttp.PostAsync($"http://127.0.0.1:{rcPort}/core/quit", emptyContent);
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    await proc.WaitForExitAsync(cts.Token);
                }
                catch
                {
                }
            }

            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
            StateChanged?.Invoke(ConnectionState.Disconnected, "Отключено");
        }
    }

    public void ForceUnmountSync()
    {
        var proc = _mountProcess;
        var rcPort = _rcPort;
        _mountProcess = null;
        _mountedDrive = null;
        _rcPort = 0;

        if (proc is null || proc.HasExited)
        {
            proc?.Dispose();
            return;
        }

        try
        {
            if (rcPort > 0)
            {
                using var content = new StringContent("{}", Encoding.UTF8, "application/json");
                _rcHttp.PostAsync($"http://127.0.0.1:{rcPort}/core/quit", content).GetAwaiter().GetResult();
                if (proc.WaitForExit(4000))
                    return;
            }
        }
        catch
        {
        }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch
        {
        }
        finally
        {
            proc.Dispose();
        }
    }

    private static async Task<string> ObscurePasswordAsync(string rcloneExe, string password, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = rcloneExe,
            Arguments = "obscure -",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Не удалось запустить rclone obscure.");
        await proc.StandardInput.WriteAsync(password);
        proc.StandardInput.Close();

        var result = (await proc.StandardOutput.ReadToEndAsync(ct)).Trim();
        await proc.WaitForExitAsync(ct);
        if (proc.ExitCode != 0 || string.IsNullOrEmpty(result))
            throw new InvalidOperationException("Ошибка подготовки пароля для rclone.");

        return result;
    }

    private static void ApplyRcloneEnv(ProcessStartInfo psi, AppSettings settings, string effectiveSftpHost, string obscuredPass)
    {
        psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_USER"] = settings.Username.Trim();
        psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_PASS"] = obscuredPass;

        if (settings.Protocol == MountProtocol.Sftp)
        {
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_TYPE"] = "sftp";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_HOST"] = effectiveSftpHost;
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_PORT"] = settings.SftpPort.ToString();
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_KNOWN_HOSTS_FILE"] = "none";
        }
        else
        {
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_TYPE"] = "webdav";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_URL"] = settings.WebDavUrl.Trim();
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_VENDOR"] = "other";
        }
    }

    private static int GetFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private string GetRecentErrors()
    {
        lock (_recentErrors)
        {
            return string.Join(" | ", _recentErrors.Where(l => !l.Contains("NOTICE:")).TakeLast(3));
        }
    }

    public void Dispose()
    {
        ForceUnmountSync();
        _rcHttp.Dispose();
        _gate.Dispose();
    }
}
