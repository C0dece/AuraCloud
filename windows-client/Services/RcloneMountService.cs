using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AuraCloud.Models;

namespace AuraCloud.Services;

/// <summary>
/// Manages rclone mount + WinFsp lifecycle cleanly without visible console windows.
/// Uses rclone's local RC HTTP endpoint for graceful unmount on exit and a Win32 Job Object
/// so Windows terminates rclone immediately if the parent process exits unexpectedly.
/// </summary>
public sealed class RcloneMountService : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _rcHttp = new() { Timeout = TimeSpan.FromSeconds(5) };

    private Process? _mountProcess;
    private IntPtr _jobHandle;
    private int _rcPort;
    private string? _mountedDrive;
    private readonly List<(Process Proc, int RcPort, string Drive, string VirtualPath)> _extraMounts = new();
    private readonly List<string> _recentErrors = new();

    public bool IsMounted => _mountProcess is { HasExited: false } && !string.IsNullOrEmpty(_mountedDrive);
    public string? MountedDrive => IsMounted ? _mountedDrive : null;
    public IReadOnlyList<(string Drive, string VirtualPath)> MountedExtraDrives
    {
        get
        {
            lock (_extraMounts)
                return _extraMounts.Where(x => !x.Proc.HasExited).Select(x => (x.Drive, x.VirtualPath)).ToList();
        }
    }
    public string? ActiveRouteLabel { get; private set; }
    public string? LastMountWarning { get; private set; }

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

            CleanupOrphanedAuraCloudRclone();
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
            LastMountWarning = null;

            var obscuredPass = await ObscurePasswordAsync(rcloneExe, password, ct);
            var cacheDir = GetVfsCacheDirectory(settings);
            Directory.CreateDirectory(cacheDir);
            var vfsMode = settings.VfsCacheMode == "full" ? "full" : "writes";
            var cacheMaxGb = Math.Clamp(settings.VfsCacheMaxSizeGb, 5, 500);

            var (effectiveSftpHost, useLan) = await ResolveSftpEndpointAsync(settings);
            ActiveRouteLabel = settings.Protocol == MountProtocol.Sftp
                ? (useLan ? $"Локальная сеть • {effectiveSftpHost}:{settings.SftpPort}" : $"Интернет • {effectiveSftpHost}:{settings.SftpPort}")
                : $"WebDAV • {settings.WebDavUrl}";

            var (proc, rcPort) = await LaunchMountInstanceAsync(
                rcloneExe,
                remoteSubPath: "/",
                drive: drive,
                volName: "AuraCloud",
                vfsMode: vfsMode,
                cacheMaxGb: cacheMaxGb,
                cacheDir: cacheDir,
                settings: settings,
                effectiveSftpHost: effectiveSftpHost,
                obscuredPass: obscuredPass,
                isPrimary: true,
                ct: ct);

            _mountProcess = proc;
            _rcPort = rcPort;
            _mountedDrive = drive;

            // Mount optional extra partition letters
            var warnings = new List<string>();
            var usedDrives = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { drive };
            foreach (var extra in settings.ExtraMounts.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.DriveLetter) && !string.IsNullOrWhiteSpace(m.VirtualPath)))
            {
                var exDrive = SettingsAndSecrets.NormalizeDriveLetter(extra.DriveLetter);
                if (!usedDrives.Add(exDrive))
                {
                    warnings.Add($"Раздел «{extra.Label}»: буква {exDrive} дублируется.");
                    continue;
                }
                if (DriveInfo.GetDrives().Any(d => d.Name.StartsWith(exDrive, StringComparison.OrdinalIgnoreCase)))
                {
                    warnings.Add($"Раздел «{extra.Label}»: буква {exDrive} уже занята.");
                    continue;
                }

                try
                {
                    var labelClean = string.IsNullOrWhiteSpace(extra.Label) ? "Раздел" : extra.Label.Trim();
                    var safeVol = $"AuraCloud ({labelClean})".Replace("\"", "");
                    var (exProc, exRc) = await LaunchMountInstanceAsync(
                        rcloneExe,
                        remoteSubPath: extra.VirtualPath,
                        drive: exDrive,
                        volName: safeVol,
                        vfsMode: vfsMode,
                        cacheMaxGb: cacheMaxGb,
                        cacheDir: cacheDir,
                        settings: settings,
                        effectiveSftpHost: effectiveSftpHost,
                        obscuredPass: obscuredPass,
                        isPrimary: false,
                        ct: ct);
                    lock (_extraMounts)
                        _extraMounts.Add((exProc, exRc, exDrive, extra.VirtualPath));
                }
                catch (Exception ex)
                {
                    warnings.Add($"Раздел «{extra.Label}» ({exDrive}): {ex.Message}");
                }
            }

            if (warnings.Count > 0)
                LastMountWarning = string.Join(" ", warnings);

            var extraSummary = MountedExtraDrives.Count > 0
                ? $", +{string.Join(", ", MountedExtraDrives.Select(e => e.Drive))}"
                : string.Empty;
            StateChanged?.Invoke(ConnectionState.Connected, $"Подключено ({drive}{extraSummary})");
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

    private async Task<(Process Proc, int RcPort)> LaunchMountInstanceAsync(
        string rcloneExe,
        string remoteSubPath,
        string drive,
        string volName,
        string vfsMode,
        int cacheMaxGb,
        string cacheDir,
        AppSettings settings,
        string effectiveSftpHost,
        string obscuredPass,
        bool isPrimary,
        CancellationToken ct)
    {
        var rcPort = GetFreeLoopbackPort();
        var sub = (remoteSubPath ?? "/").Replace('\\', '/').Trim('/');
        var remoteSpec = string.IsNullOrEmpty(sub) ? "auracloud:" : $"auracloud:{sub}";
        var bufferSize = "32M";
        var extraVfsFlags = vfsMode == "full"
            ? "--vfs-read-chunk-streams 4 --vfs-read-ahead 32M --vfs-cache-min-free-space 4G"
            : "--vfs-read-chunk-streams 2";

        var psi = new ProcessStartInfo
        {
            FileName = rcloneExe,
            Arguments = $"mount \"{remoteSpec}\" {drive} --config NUL --network-mode --vfs-cache-mode {vfsMode} --vfs-write-back 1s --vfs-cache-max-age 72h --vfs-cache-max-size {cacheMaxGb}G --vfs-fast-fingerprint --vfs-read-chunk-size 4M --vfs-read-chunk-size-limit 16M --vfs-read-wait 20ms {extraVfsFlags} --buffer-size {bufferSize} --transfers 8 --checkers 8 --low-level-retries 50 --retries 10 --retries-sleep 2s --contimeout 30s --timeout 5m --dir-cache-time 2m --attr-timeout 15s --poll-interval 0 --cache-dir \"{cacheDir}\" --volname \"{volName}\" --rc --rc-addr 127.0.0.1:{rcPort} --rc-no-auth",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            StandardErrorEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom
        };
        ApplyRcloneEnv(psi, settings, effectiveSftpHost, obscuredPass);

        if (isPrimary)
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
        if (isPrimary)
        {
            proc.Exited += (_, _) =>
            {
                if (_mountProcess == proc)
                {
                    var wasDrive = _mountedDrive;
                    _mountProcess = null;
                    _mountedDrive = null;
                    _rcPort = 0;
                    if (!string.IsNullOrEmpty(wasDrive))
                        StateChanged?.Invoke(ConnectionState.Disconnected, "Диск отключён");
                }
            };
        }

        if (!proc.Start())
            throw new InvalidOperationException("Не удалось запустить процесс rclone.");

        AttachKillOnCloseJob(proc);
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();

        var rootPath = $"{drive}\\";
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (proc.HasExited)
            {
                var err = GetRecentErrors();
                proc.Dispose();
                throw new InvalidOperationException(string.IsNullOrWhiteSpace(err)
                    ? $"rclone завершился с кодом {proc.ExitCode}."
                    : $"Ошибка монтирования rclone: {err}");
            }

            if (Directory.Exists(rootPath))
                return (proc, rcPort);

            await Task.Delay(250, ct);
        }

        await StopProcessAsync(proc, rcPort);
        throw new TimeoutException($"Диск {drive} не появился в течение 15 секунд. {GetRecentErrors()}");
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
                ApiReachable = true,
                Disks = apiCheck.Disks ?? new(),
                Mounts = apiCheck.Mounts ?? new()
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
                Source = apiCheck.Disks is { Count: > 1 }
                    ? $"Диски сервера ({apiCheck.Disks.Count})"
                    : "Диск сервера (AuraCloud)",
                UserDescription = apiCheck.Description,
                ApiReachable = true,
                Disks = apiCheck.Disks ?? new(),
                Mounts = apiCheck.Mounts ?? new()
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

        List<(Process Proc, int RcPort, string Drive, string VirtualPath)> extras;
        lock (_extraMounts)
        {
            extras = _extraMounts.ToList();
            _extraMounts.Clear();
        }

        foreach (var ex in extras)
            await StopProcessAsync(ex.Proc, ex.RcPort);

        if (proc is not null)
            await StopProcessAsync(proc, rcPort);

        StateChanged?.Invoke(ConnectionState.Disconnected, "Отключено");
    }

    private async Task StopProcessAsync(Process proc, int rcPort)
    {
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
                catch { }
            }

            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(3000);
            }
        }
        catch { }
        finally { proc.Dispose(); }
    }

    public void ForceUnmountSync()
    {
        var proc = _mountProcess;
        var rcPort = _rcPort;
        _mountProcess = null;
        _mountedDrive = null;
        _rcPort = 0;

        List<(Process Proc, int RcPort, string Drive, string VirtualPath)> extras;
        lock (_extraMounts)
        {
            extras = _extraMounts.ToList();
            _extraMounts.Clear();
        }

        foreach (var ex in extras)
            StopProcessSync(ex.Proc, ex.RcPort);

        if (proc is not null)
            StopProcessSync(proc, rcPort);
    }

    private void StopProcessSync(Process proc, int rcPort)
    {
        if (proc.HasExited)
        {
            proc.Dispose();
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
        catch { }

        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch { }
        finally { proc.Dispose(); }
    }

    public static string GetVfsCacheDirectory(AppSettings? settings = null)
    {
        if (!string.IsNullOrWhiteSpace(settings?.VfsCacheDir))
            return Path.GetFullPath(settings.VfsCacheDir.Trim());

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraCloud",
            "vfs-cache");
    }

    public static long GetVfsCacheUsedBytes(AppSettings? settings = null)
    {
        var dir = GetVfsCacheDirectory(settings);
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
            }
        }
        catch { }
        return total;
    }

    public async Task ClearVfsCacheAsync(AppSettings? settings = null)
    {
        await _gate.WaitAsync();
        try
        {
            if (IsMounted)
                throw new InvalidOperationException("Сначала отключите диск, затем очистите кэш.");

            var dir = GetVfsCacheDirectory(settings);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
                Directory.CreateDirectory(dir);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal static async Task<(string EffectiveHost, bool UsingLan)> ResolveSftpEndpointAsync(AppSettings settings)
    {
        var useLan = settings.Protocol == MountProtocol.Sftp
            && settings.PreferLan
            && !string.IsNullOrWhiteSpace(settings.LanHost)
            && await IsTcpReachableAsync(settings.LanHost, settings.SftpPort);
        var host = useLan ? settings.LanHost.Trim() : settings.SftpHost.Trim();
        return (host, useLan);
    }

    internal static async Task<string> ObscurePasswordAsync(string rcloneExe, string password, CancellationToken ct)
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

    internal static void ApplyRcloneEnv(ProcessStartInfo psi, AppSettings settings, string effectiveSftpHost, string obscuredPass)
    {
        psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_USER"] = settings.Username.Trim();
        psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_PASS"] = obscuredPass;

        if (settings.Protocol == MountProtocol.Sftp)
        {
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_TYPE"] = "sftp";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_HOST"] = effectiveSftpHost;
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_PORT"] = settings.SftpPort.ToString();
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_KNOWN_HOSTS_FILE"] = "none";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_SHELL_TYPE"] = "none";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_CHUNK_SIZE"] = "256k";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_CONCURRENCY"] = "16";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_DISABLE_HASHCHECK"] = "true";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_IDLE_TIMEOUT"] = "0";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_MULTITHREAD_UPLOAD"] = "true";
            psi.EnvironmentVariables["RCLONE_CONFIG_AURACLOUD_CIPHERS"] = "aes128-gcm@openssh.com aes256-gcm@openssh.com aes128-ctr aes256-ctr chacha20-poly1305@openssh.com";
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

    public static void CleanupOrphanedAuraCloudRclone()
    {
        var bundledExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "rclone", "rclone.exe"));
        var siblingExe = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "rclone.exe"));
        foreach (var p in Process.GetProcessesByName("rclone"))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (!string.IsNullOrEmpty(path) &&
                    (string.Equals(Path.GetFullPath(path), bundledExe, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(Path.GetFullPath(path), siblingExe, StringComparison.OrdinalIgnoreCase)))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
            }
            catch
            {
                // Ignore access denied or already exited.
            }
            finally
            {
                p.Dispose();
            }
        }
    }

    private void AttachKillOnCloseJob(Process proc)
    {
        try
        {
            if (_jobHandle == IntPtr.Zero)
            {
                _jobHandle = CreateJobObject(IntPtr.Zero, null);
                if (_jobHandle != IntPtr.Zero)
                {
                    var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
                    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
                    int length = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
                    IntPtr ptr = Marshal.AllocHGlobal(length);
                    try
                    {
                        Marshal.StructureToPtr(info, ptr, false);
                        SetInformationJobObject(_jobHandle, JobObjectExtendedLimitInformation, ptr, (uint)length);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(ptr);
                    }
                }
            }
            if (_jobHandle != IntPtr.Zero)
                AssignProcessToJobObject(_jobHandle, proc.Handle);
        }
        catch
        {
            // Non-fatal fallback: ForceUnmountSync still cleans up on normal exit.
        }
    }

    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000;

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObject(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoType, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    public void Dispose()
    {
        ForceUnmountSync();
        if (_jobHandle != IntPtr.Zero)
        {
            CloseHandle(_jobHandle);
            _jobHandle = IntPtr.Zero;
        }
        _rcHttp.Dispose();
        _gate.Dispose();
    }
}
