using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AuraCloud.Models;

namespace AuraCloud.Services;

public sealed record OfflineMirrorStatus(
    OfflineMirrorState State,
    DateTime? LastSyncUtc,
    string Message);

/// <summary>
/// Manages local offline mirrors of server folders using rclone bisync + FileSystemWatcher.
/// </summary>
public sealed class OfflineMirrorService : IDisposable
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly TimeSpan DebounceDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PullSuppressDuration = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PeriodicPullInterval = TimeSpan.FromMinutes(5);
    private static readonly Regex ObsidianWorkspaceRegex = new(@"^\.obsidian/workspace.*\.json$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private readonly SettingsAndSecrets _store;
    private readonly string _workDir;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _pairLocks = new();
    private readonly ConcurrentDictionary<string, FileSystemWatcher> _watchers = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _debounceCts = new();
    private readonly ConcurrentDictionary<string, OfflineMirrorStatus> _statuses = new();
    private readonly ConcurrentDictionary<string, bool> _isPulling = new();
    private readonly ConcurrentDictionary<string, DateTime> _suppressUntilUtc = new();
    private readonly ConcurrentDictionary<string, Process> _activeProcesses = new();
    private readonly object _persistLock = new();
    private readonly CancellationTokenSource _serviceCts = new();
    private bool _disposed;

    public event Action? StatusChanged;

    public OfflineMirrorService(SettingsAndSecrets store)
    {
        _store = store;
        _workDir = Path.Combine(store.AppDataDir, "bisync_workdir");
        Directory.CreateDirectory(_workDir);
        _ = RunPeriodicLoopAsync(_serviceCts.Token);
    }

    public OfflineMirrorStatus GetStatus(string pairId)
    {
        if (_statuses.TryGetValue(pairId, out var status))
            return status;

        var pair = _store.LoadSettings().OfflineMirrors.FirstOrDefault(p => p.Id == pairId);
        return new OfflineMirrorStatus(
            pair?.PendingLocalChanges == true ? OfflineMirrorState.Pending : OfflineMirrorState.Idle,
            pair?.LastSyncUtc,
            string.Empty);
    }

    public void ReloadWatchers()
    {
        if (_disposed) return;

        var settings = _store.LoadSettings();
        var active = settings.OfflineMirrors
            .Where(p => p.Enabled && p.RealtimeEnabled && !string.IsNullOrWhiteSpace(p.LocalPath))
            .ToDictionary(p => p.Id, p => p);

        foreach (var existingId in _watchers.Keys.ToList())
        {
            if (!active.ContainsKey(existingId))
                StopWatcher(existingId);
        }

        foreach (var pair in active.Values)
        {
            EnsureWatcher(pair);
        }

        foreach (var pair in settings.OfflineMirrors)
        {
            if (!_statuses.ContainsKey(pair.Id))
            {
                _statuses[pair.Id] = new OfflineMirrorStatus(
                    pair.PendingLocalChanges ? OfflineMirrorState.Pending : OfflineMirrorState.Idle,
                    pair.LastSyncUtc,
                    string.Empty);
            }
        }

        StatusChanged?.Invoke();
    }

    public void StopAllWatchers()
    {
        foreach (var id in _watchers.Keys.ToList())
            StopWatcher(id);
    }

    public Task SyncNowAsync(string pairId)
    {
        if (_disposed) return Task.CompletedTask;
        return Task.Run(() => RunBisyncInternalAsync(pairId, isPull: true, _serviceCts.Token));
    }

    public void TriggerPullAll()
    {
        if (_disposed) return;
        var pairs = _store.LoadSettings().OfflineMirrors.Where(p => p.Enabled).ToList();
        foreach (var pair in pairs)
        {
            var id = pair.Id;
            _ = Task.Run(() => RunBisyncInternalAsync(id, isPull: true, _serviceCts.Token));
        }
    }

    public void RemovePairState(string pairId)
    {
        StopWatcher(pairId);
        _statuses.TryRemove(pairId, out _);
        _isPulling.TryRemove(pairId, out _);
        _suppressUntilUtc.TryRemove(pairId, out _);
        if (_pairLocks.TryRemove(pairId, out var sem))
            sem.Dispose();
    }

    public static bool ShouldIgnoreRelativePath(string relativePath)
    {
        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(normalized)) return false;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;

        var fileName = segments[^1];
        if (segments.Any(s => string.Equals(s, ".trash", StringComparison.OrdinalIgnoreCase))) return true;
        if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return true;
        if (fileName.StartsWith('.') && fileName.EndsWith(".swp", StringComparison.OrdinalIgnoreCase)) return true;
        if (ObsidianWorkspaceRegex.IsMatch(normalized)) return true;

        return false;
    }

    private void EnsureWatcher(OfflineMirrorPair pair)
    {
        if (_watchers.ContainsKey(pair.Id))
            return;

        try
        {
            Directory.CreateDirectory(pair.LocalPath);
            var watcher = new FileSystemWatcher(pair.LocalPath)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            watcher.Created += (_, e) => OnFileEvent(pair.Id, pair.LocalPath, e.FullPath);
            watcher.Changed += (_, e) => OnFileEvent(pair.Id, pair.LocalPath, e.FullPath);
            watcher.Deleted += (_, e) => OnFileEvent(pair.Id, pair.LocalPath, e.FullPath);
            watcher.Renamed += (_, e) =>
            {
                OnFileEvent(pair.Id, pair.LocalPath, e.OldFullPath);
                OnFileEvent(pair.Id, pair.LocalPath, e.FullPath);
            };
            watcher.Error += (_, _) =>
            {
                // Recreate on next reload if watcher overflows
                StopWatcher(pair.Id);
            };

            if (!_watchers.TryAdd(pair.Id, watcher))
                watcher.Dispose();
        }
        catch (Exception ex)
        {
            SetStatus(pair.Id, OfflineMirrorState.Error, pair.LastSyncUtc, $"Не удалось отслеживать папку: {ex.Message}");
        }
    }

    private void StopWatcher(string pairId)
    {
        if (_debounceCts.TryRemove(pairId, out var cts))
        {
            cts.Cancel();
            cts.Dispose();
        }
        if (_watchers.TryRemove(pairId, out var watcher))
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
    }

    private void OnFileEvent(string pairId, string rootDir, string fullPath)
    {
        if (_disposed) return;
        if (_isPulling.TryGetValue(pairId, out var pulling) && pulling) return;
        if (_suppressUntilUtc.TryGetValue(pairId, out var suppressUntil) && DateTime.UtcNow < suppressUntil) return;

        var rel = Path.GetRelativePath(rootDir, fullPath);
        if (ShouldIgnoreRelativePath(rel)) return;

        var prev = GetStatus(pairId);
        SetStatus(pairId, OfflineMirrorState.Pending, prev.LastSyncUtc, string.Empty);

        var newCts = new CancellationTokenSource();
        if (_debounceCts.TryGetValue(pairId, out var oldCts))
        {
            oldCts.Cancel();
            oldCts.Dispose();
        }
        _debounceCts[pairId] = newCts;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(DebounceDelay, newCts.Token);
                await RunBisyncInternalAsync(pairId, isPull: false, _serviceCts.Token);
            }
            catch (OperationCanceledException)
            {
                // Superseded by newer file event.
            }
        });
    }

    private async Task RunPeriodicLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(PeriodicPullInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                var pairs = _store.LoadSettings().OfflineMirrors.Where(p => p.Enabled).ToList();
                foreach (var pair in pairs)
                {
                    if (ct.IsCancellationRequested) break;
                    await RunBisyncInternalAsync(pair.Id, isPull: !pair.PendingLocalChanges, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RunBisyncInternalAsync(string pairId, bool isPull, CancellationToken ct)
    {
        var sem = _pairLocks.GetOrAdd(pairId, _ => new SemaphoreSlim(1, 1));
        if (!await sem.WaitAsync(0, ct))
        {
            // Already syncing this pair.
            return;
        }

        try
        {
            var settings = _store.LoadSettings();
            var pair = settings.OfflineMirrors.FirstOrDefault(p => p.Id == pairId);
            if (pair is null || !pair.Enabled)
                return;

            var password = _store.LoadPassword();
            if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
            {
                SetStatus(pair.Id, OfflineMirrorState.Offline, pair.LastSyncUtc, "Требуется вход");
                return;
            }

            var rcloneExe = RcloneMountService.FindRcloneExe();
            if (rcloneExe is null)
            {
                SetStatus(pair.Id, OfflineMirrorState.Error, pair.LastSyncUtc, "Не найден rclone.exe");
                return;
            }

            Directory.CreateDirectory(pair.LocalPath);

            var reachable = await IsServerReachableAsync(settings);
            if (!reachable)
            {
                if (!isPull && !pair.PendingLocalChanges)
                {
                    UpdatePair(pair.Id, p => p.PendingLocalChanges = true);
                }
                SetStatus(pair.Id, OfflineMirrorState.Offline, pair.LastSyncUtc, string.Empty);
                return;
            }

            SetStatus(pair.Id, OfflineMirrorState.Syncing, pair.LastSyncUtc, string.Empty);
            _isPulling[pair.Id] = true;

            var obscuredPass = await RcloneMountService.ObscurePasswordAsync(rcloneExe, password, ct);
            var (effectiveSftpHost, _) = await RcloneMountService.ResolveSftpEndpointAsync(settings);

            var sub = (pair.RemotePath ?? "/").Replace('\\', '/').Trim('/');
            var remoteSpec = string.IsNullOrEmpty(sub) ? "auracloud:" : $"auracloud:{sub}";
            var resyncFlag = pair.Initialized ? string.Empty : " --resync";

            var args =
                $"bisync \"{pair.LocalPath}\" \"{remoteSpec}\" --config NUL --workdir \"{_workDir}\" " +
                "--create-empty-src-dirs --conflict-resolve newer --conflict-loser num --resilient --recover --force" +
                $"{resyncFlag} " +
                "--exclude \"*.tmp\" --exclude \".*.swp\" --exclude \".trash/**\" --exclude \".obsidian/workspace*.json\" " +
                "--transfers 4 --checkers 6 --contimeout 15s --timeout 2m --retries 2 --low-level-retries 5 --use-json-log";

            var psi = new ProcessStartInfo
            {
                FileName = rcloneExe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                StandardErrorEncoding = Utf8NoBom,
                StandardOutputEncoding = Utf8NoBom
            };
            RcloneMountService.ApplyRcloneEnv(psi, settings, effectiveSftpHost, obscuredPass);

            string lastError = string.Empty;
            int exitCode = -1;
            using (var proc = new Process { StartInfo = psi })
            {
                proc.ErrorDataReceived += (_, e) =>
                {
                    if (!string.IsNullOrWhiteSpace(e.Data) && e.Data.Contains("\"level\":\"error\"", StringComparison.OrdinalIgnoreCase))
                        lastError = e.Data;
                };
                proc.OutputDataReceived += (_, _) => { };

                if (!proc.Start())
                {
                    SetStatus(pair.Id, OfflineMirrorState.Error, pair.LastSyncUtc, "Не удалось запустить rclone");
                    return;
                }

                _activeProcesses[pair.Id] = proc;
                proc.BeginErrorReadLine();
                proc.BeginOutputReadLine();

                try
                {
                    await proc.WaitForExitAsync(ct);
                    exitCode = proc.ExitCode;
                }
                finally
                {
                    _activeProcesses.TryRemove(pair.Id, out _);
                }
            }

            if (exitCode == 0)
            {
                var now = DateTime.UtcNow;
                UpdatePair(pair.Id, p =>
                {
                    p.Initialized = true;
                    p.PendingLocalChanges = false;
                    p.LastSyncUtc = now;
                });
                SetStatus(pair.Id, OfflineMirrorState.Idle, now, string.Empty);
            }
            else if (!await IsServerReachableAsync(settings))
            {
                UpdatePair(pair.Id, p => p.PendingLocalChanges = true);
                SetStatus(pair.Id, OfflineMirrorState.Offline, pair.LastSyncUtc, string.Empty);
            }
            else
            {
                var brief = string.IsNullOrWhiteSpace(lastError) ? $"Код выхода: {exitCode}" : ExtractShortError(lastError);
                SetStatus(pair.Id, OfflineMirrorState.Error, pair.LastSyncUtc, brief);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown in progress.
        }
        catch (Exception ex)
        {
            SetStatus(pairId, OfflineMirrorState.Error, null, ex.Message);
        }
        finally
        {
            _suppressUntilUtc[pairId] = DateTime.UtcNow + PullSuppressDuration;
            _isPulling[pairId] = false;
            sem.Release();
        }
    }

    private static async Task<bool> IsServerReachableAsync(AppSettings settings)
    {
        if (settings.Protocol == MountProtocol.Sftp)
        {
            var (host, _) = await RcloneMountService.ResolveSftpEndpointAsync(settings);
            return await RcloneMountService.IsTcpReachableAsync(host, settings.SftpPort, 600);
        }

        if (Uri.TryCreate(settings.WebDavUrl, UriKind.Absolute, out var uri))
        {
            var port = uri.Port > 0 ? uri.Port : (uri.Scheme == "https" ? 443 : 80);
            return await RcloneMountService.IsTcpReachableAsync(uri.Host, port, 600);
        }

        return false;
    }

    private void UpdatePair(string pairId, Action<OfflineMirrorPair> mutate)
    {
        lock (_persistLock)
        {
            var settings = _store.LoadSettings();
            var pair = settings.OfflineMirrors.FirstOrDefault(p => p.Id == pairId);
            if (pair is null) return;
            mutate(pair);
            _store.SaveSettings(settings);
        }
    }

    private void SetStatus(string pairId, OfflineMirrorState state, DateTime? lastSyncUtc, string message)
    {
        var prev = _statuses.TryGetValue(pairId, out var existing) ? existing : null;
        _statuses[pairId] = new OfflineMirrorStatus(state, lastSyncUtc ?? prev?.LastSyncUtc, message);
        StatusChanged?.Invoke();
    }

    private static string ExtractShortError(string jsonLine)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(jsonLine);
            if (doc.RootElement.TryGetProperty("msg", out var msg))
            {
                var text = msg.GetString() ?? jsonLine;
                return Regex.Replace(text, @"\x1B\[[0-9;]*m", string.Empty).Trim();
            }
        }
        catch
        {
        }
        return jsonLine.Length > 120 ? jsonLine[..120] : jsonLine;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _serviceCts.Cancel();
        StopAllWatchers();

        foreach (var proc in _activeProcesses.Values)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch
            {
            }
        }
        _activeProcesses.Clear();
        _serviceCts.Dispose();

        foreach (var sem in _pairLocks.Values)
            sem.Dispose();
        _pairLocks.Clear();
    }
}
