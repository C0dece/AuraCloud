using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AuraCloud.Models;
using Microsoft.Win32.SafeHandles;

namespace AuraCloud.Services;

/// <summary>
/// Resumable chunked download manager over AuraCloud HTTP Range API (/api/files/download).
/// Stores partial data in *.auracloud-part and chunk state in *.auracloud-state so transfers survive
/// network drops, sleep, pauses, and app/PC restarts.
/// </summary>
public sealed class DownloadManagerService : IDisposable
{
    private const int ChunkSize = 8 * 1024 * 1024; // 8 MiB
    private const int MaxParallelStreams = 4;
    private const int ReadBufferSize = 128 * 1024;
    private const int MaxChunkRetries = 20;
    private const string PartSuffix = ".auracloud-part";
    private const string StateSuffix = ".auracloud-state";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly SettingsAndSecrets _store;
    private readonly AuraCloudApiClient _apiClient;
    private readonly string _queuePath;
    private readonly object _gate = new();
    private readonly List<DownloadTaskRecord> _tasks = new();
    private readonly SemaphoreSlim _workerGate = new(1, 1);

    private CancellationTokenSource? _activeTaskCts;
    private string? _activeTaskId;
    private bool _disposed;
    private DateTime _lastUiNotifyUtc = DateTime.MinValue;

    public event Action? TasksChanged;

    public DownloadManagerService(SettingsAndSecrets store, AuraCloudApiClient apiClient)
    {
        _store = store;
        _apiClient = apiClient;
        _queuePath = Path.Combine(store.AppDataDir, "downloads.json");
        LoadQueue();
    }

    public List<DownloadTaskRecord> GetTasksSnapshot()
    {
        lock (_gate)
        {
            return _tasks.Select(CloneRecord).OrderByDescending(t => t.CreatedAtUtc).ToList();
        }
    }

    public int GetActiveCount()
    {
        lock (_gate)
        {
            return _tasks.Count(t => t.Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Queued);
        }
    }

    public static string ResolveDefaultDownloadFolder(AppSettings settings)
    {
        if (!string.IsNullOrWhiteSpace(settings.DefaultDownloadDir) && Directory.Exists(settings.DefaultDownloadDir))
            return settings.DefaultDownloadDir;

        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (!string.IsNullOrWhiteSpace(desktop) && Directory.Exists(desktop))
            return desktop;

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    public static bool TryMapMountedPathToRemote(
        string localPath,
        AppSettings settings,
        string? activeMountedDrive,
        out string remotePath,
        IReadOnlyList<(string Drive, string VirtualPath)>? extraMountedDrives = null)
    {
        remotePath = "/";
        if (string.IsNullOrWhiteSpace(localPath)) return false;

        var full = Path.GetFullPath(localPath.Trim());

        bool MatchesDrive(string drive, string baseVirtual, out string mapped)
        {
            mapped = "/";
            if (!full.StartsWith(drive, StringComparison.OrdinalIgnoreCase))
                return false;
            if (full.Length > drive.Length && full[drive.Length] != Path.DirectorySeparatorChar && full[drive.Length] != Path.AltDirectorySeparatorChar)
                return false;

            var rel = full[drive.Length..].Replace('\\', '/').Trim('/');
            var prefix = baseVirtual.Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(prefix))
                mapped = string.IsNullOrEmpty(rel) ? "/" : "/" + rel;
            else
                mapped = string.IsNullOrEmpty(rel) ? "/" + prefix : $"/{prefix}/{rel}";
            return true;
        }

        var primaryDrive = SettingsAndSecrets.NormalizeDriveLetter(!string.IsNullOrWhiteSpace(activeMountedDrive) ? activeMountedDrive : settings.DriveLetter);
        if (MatchesDrive(primaryDrive, "/", out remotePath))
            return true;

        if (extraMountedDrives is not null)
        {
            foreach (var (exDrive, vpath) in extraMountedDrives)
            {
                if (MatchesDrive(SettingsAndSecrets.NormalizeDriveLetter(exDrive), vpath, out remotePath))
                    return true;
            }
        }

        foreach (var ex in settings.ExtraMounts.Where(m => m.Enabled && !string.IsNullOrWhiteSpace(m.DriveLetter) && !string.IsNullOrWhiteSpace(m.VirtualPath)))
        {
            if (MatchesDrive(SettingsAndSecrets.NormalizeDriveLetter(ex.DriveLetter), ex.VirtualPath, out remotePath))
                return true;
        }

        return false;
    }

    public DownloadTaskRecord EnqueueDownload(string remotePath, bool isDirectory, string localTargetPath, long initialSizeHint = 0)
    {
        var normRemote = NormalizeRemotePath(remotePath);
        var name = normRemote == "/" ? "AuraCloud" : normRemote.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
        var fullTarget = Path.GetFullPath(localTargetPath);

        DownloadTaskRecord record;
        lock (_gate)
        {
            var existing = _tasks.FirstOrDefault(t =>
                string.Equals(t.LocalTargetPath, fullTarget, StringComparison.OrdinalIgnoreCase) &&
                t.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Failed);

            if (existing is not null)
            {
                existing.Status = DownloadTaskStatus.Queued;
                existing.ErrorMessage = null;
                existing.StatusNote = "В очереди";
                existing.SpeedBytesPerSec = 0;
                record = existing;
            }
            else
            {
                record = new DownloadTaskRecord
                {
                    RemotePath = normRemote,
                    DisplayName = name,
                    IsDirectory = isDirectory,
                    LocalTargetPath = fullTarget,
                    Status = DownloadTaskStatus.Queued,
                    TotalBytes = initialSizeHint,
                    StatusNote = "В очереди"
                };
                _tasks.Add(record);
            }

            SaveQueueLocked();
        }

        NotifyChanged(force: true);
        _ = RunQueueLoopAsync();
        return CloneRecord(record);
    }

    public void PauseTask(string taskId)
    {
        CancellationTokenSource? ctsToCancel = null;
        lock (_gate)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == taskId);
            if (task is null) return;

            if (task.Status == DownloadTaskStatus.Queued)
            {
                task.Status = DownloadTaskStatus.Paused;
                task.SpeedBytesPerSec = 0;
                task.StatusNote = "На паузе";
                SaveQueueLocked();
            }
            else if (task.Status == DownloadTaskStatus.Downloading && _activeTaskId == taskId)
            {
                task.Status = DownloadTaskStatus.Paused;
                task.SpeedBytesPerSec = 0;
                task.StatusNote = "Пауза...";
                ctsToCancel = _activeTaskCts;
            }
        }

        ctsToCancel?.Cancel();
        NotifyChanged(force: true);
    }

    public void ResumeTask(string taskId)
    {
        lock (_gate)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == taskId);
            if (task is null) return;
            if (task.Status is not (DownloadTaskStatus.Paused or DownloadTaskStatus.Failed))
                return;

            task.Status = DownloadTaskStatus.Queued;
            task.ErrorMessage = null;
            task.SpeedBytesPerSec = 0;
            task.StatusNote = "В очереди";
            SaveQueueLocked();
        }

        NotifyChanged(force: true);
        _ = RunQueueLoopAsync();
    }

    public void ResumeAllPaused()
    {
        var any = false;
        lock (_gate)
        {
            foreach (var task in _tasks.Where(t => t.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Failed))
            {
                task.Status = DownloadTaskStatus.Queued;
                task.ErrorMessage = null;
                task.SpeedBytesPerSec = 0;
                task.StatusNote = "В очереди";
                any = true;
            }
            if (any)
                SaveQueueLocked();
        }

        if (any)
        {
            NotifyChanged(force: true);
            _ = RunQueueLoopAsync();
        }
    }

    public void CancelAndRemoveTask(string taskId)
    {
        CancellationTokenSource? ctsToCancel = null;
        DownloadTaskRecord? removed = null;
        lock (_gate)
        {
            var task = _tasks.FirstOrDefault(t => t.Id == taskId);
            if (task is null) return;

            if (task.Status == DownloadTaskStatus.Downloading && _activeTaskId == taskId)
            {
                task.Status = DownloadTaskStatus.Canceled;
                ctsToCancel = _activeTaskCts;
            }

            removed = task;
            _tasks.Remove(task);
            SaveQueueLocked();
        }

        ctsToCancel?.Cancel();
        if (removed is not null && removed.Status != DownloadTaskStatus.Completed)
        {
            _ = Task.Run(() => CleanupPartialArtifacts(removed));
        }
        NotifyChanged(force: true);
    }

    public void ClearFinished()
    {
        lock (_gate)
        {
            _tasks.RemoveAll(t => t.Status is DownloadTaskStatus.Completed or DownloadTaskStatus.Canceled);
            SaveQueueLocked();
        }
        NotifyChanged(force: true);
    }

    private async Task RunQueueLoopAsync()
    {
        if (!await _workerGate.WaitAsync(0))
            return;

        try
        {
            while (!_disposed)
            {
                DownloadTaskRecord? next;
                CancellationTokenSource cts;
                lock (_gate)
                {
                    next = _tasks
                        .Where(t => t.Status == DownloadTaskStatus.Queued)
                        .OrderBy(t => t.CreatedAtUtc)
                        .FirstOrDefault();
                    if (next is null)
                    {
                        _activeTaskId = null;
                        _activeTaskCts = null;
                        return;
                    }

                    next.Status = DownloadTaskStatus.Downloading;
                    next.ErrorMessage = null;
                    next.StatusNote = "Подключение...";
                    cts = new CancellationTokenSource();
                    _activeTaskId = next.Id;
                    _activeTaskCts = cts;
                    SaveQueueLocked();
                }

                NotifyChanged(force: true);

                try
                {
                    await ExecuteDownloadTaskAsync(next, cts.Token);
                    lock (_gate)
                    {
                        if (next.Status == DownloadTaskStatus.Downloading)
                        {
                            next.Status = DownloadTaskStatus.Completed;
                            next.SpeedBytesPerSec = 0;
                            next.BytesTransferred = next.TotalBytes > 0 ? next.TotalBytes : next.BytesTransferred;
                            next.CompletedAtUtc = DateTime.UtcNow;
                            next.StatusNote = "Готово";
                            SaveQueueLocked();
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    lock (_gate)
                    {
                        if (next.Status == DownloadTaskStatus.Downloading)
                        {
                            next.Status = DownloadTaskStatus.Paused;
                            next.StatusNote = "На паузе";
                        }
                        else if (next.Status == DownloadTaskStatus.Paused)
                        {
                            next.StatusNote = "На паузе";
                        }
                        next.SpeedBytesPerSec = 0;
                        SaveQueueLocked();
                    }
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        if (next.Status is not (DownloadTaskStatus.Paused or DownloadTaskStatus.Canceled))
                        {
                            next.Status = DownloadTaskStatus.Failed;
                            next.ErrorMessage = ex.Message;
                            next.StatusNote = "Ошибка (можно продолжить)";
                        }
                        next.SpeedBytesPerSec = 0;
                        SaveQueueLocked();
                    }
                }
                finally
                {
                    lock (_gate)
                    {
                        _activeTaskId = null;
                        _activeTaskCts = null;
                    }
                    cts.Dispose();
                    NotifyChanged(force: true);
                }
            }
        }
        finally
        {
            _workerGate.Release();
        }
    }

    private async Task ExecuteDownloadTaskAsync(DownloadTaskRecord task, CancellationToken ct)
    {
        var settings = _store.LoadSettings();
        var password = _store.LoadPassword();
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException("Требуется авторизация во вкладке «Подключение».");

        var baseUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException("Укажите адрес веб-портала во вкладке «Подключение».");

        using var session = await _apiClient.OpenSessionAsync(baseUrl, settings.Username, password, Timeout.InfiniteTimeSpan, ct);

        if (!task.IsDirectory)
        {
            await DownloadSingleFileResumableAsync(
                session,
                settings,
                password,
                task.RemotePath,
                task.LocalTargetPath,
                (transferred, total, speed, note) =>
                {
                    lock (_gate)
                    {
                        task.BytesTransferred = transferred;
                        if (total > 0) task.TotalBytes = total;
                        task.SpeedBytesPerSec = speed;
                        if (note is not null) task.StatusNote = note;
                    }
                    NotifyChanged();
                },
                ct);
            return;
        }

        // Recursive directory download manifest
        var files = new List<(string RemotePath, string LocalPath, long Size)>();
        var dirsToCreate = new List<string> { task.LocalTargetPath };
        var queue = new Queue<(string RemoteDir, string LocalDir)>();
        queue.Enqueue((task.RemotePath, task.LocalTargetPath));

        while (queue.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (remDir, locDir) = queue.Dequeue();
            var entries = await _apiClient.ListFilesAsync(session, remDir, ct);
            foreach (var e in entries)
            {
                var childLocal = Path.Combine(locDir, SanitizeRelativeSegment(e.Name));
                if (e.IsDir)
                {
                    dirsToCreate.Add(childLocal);
                    queue.Enqueue((e.Path, childLocal));
                }
                else
                {
                    files.Add((e.Path, childLocal, e.Size));
                }
            }
        }

        foreach (var d in dirsToCreate)
            Directory.CreateDirectory(d);

        var totalBytes = files.Sum(f => Math.Max(0, f.Size));
        lock (_gate)
        {
            task.TotalBytes = totalBytes;
            task.StatusNote = files.Count == 0 ? "Пустая папка" : $"Файлов: {files.Count}";
            SaveQueueLocked();
        }
        NotifyChanged(force: true);

        long completedPrefixBytes = 0;
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var file = files[i];
            var statePath = file.LocalPath + StateSuffix;

            if (File.Exists(file.LocalPath) && !File.Exists(statePath))
            {
                var existingLen = new FileInfo(file.LocalPath).Length;
                if (existingLen == file.Size)
                {
                    completedPrefixBytes += file.Size;
                    lock (_gate)
                    {
                        task.BytesTransferred = completedPrefixBytes;
                        task.StatusNote = $"{i + 1}/{files.Count}: {Path.GetFileName(file.LocalPath)}";
                    }
                    NotifyChanged();
                    continue;
                }
            }

            await DownloadSingleFileResumableAsync(
                session,
                settings,
                password,
                file.RemotePath,
                file.LocalPath,
                (fileDone, _, speed, note) =>
                {
                    lock (_gate)
                    {
                        task.BytesTransferred = completedPrefixBytes + fileDone;
                        task.SpeedBytesPerSec = speed;
                        task.StatusNote = note ?? $"{i + 1}/{files.Count}: {Path.GetFileName(file.LocalPath)}";
                    }
                    NotifyChanged();
                },
                ct);

            completedPrefixBytes += Math.Max(0, file.Size);
        }
    }

    private async Task DownloadSingleFileResumableAsync(
        AuraCloudSession session,
        AppSettings settings,
        string password,
        string remotePath,
        string localTargetPath,
        Action<long, long, double, string?> onProgress,
        CancellationToken ct)
    {
        var parentDir = Path.GetDirectoryName(localTargetPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        for (int resetAttempt = 0; resetAttempt < 2; resetAttempt++)
        {
            var probe = await _apiClient.ProbeFileAsync(session, remotePath, ct);
            var totalBytes = probe.TotalBytes;
            var etag = probe.ETag;

            if (totalBytes <= 0)
            {
                await File.WriteAllBytesAsync(localTargetPath, Array.Empty<byte>(), ct);
                onProgress(0, 0, 0, null);
                return;
            }

            var partPath = localTargetPath + PartSuffix;
            var statePath = localTargetPath + StateSuffix;
            var totalChunks = (int)((totalBytes + ChunkSize - 1) / ChunkSize);

            var state = TryLoadChunkState(statePath, partPath, remotePath, totalBytes, etag, ChunkSize);
            if (state is null)
            {
                state = new ChunkFileState
                {
                    RemotePath = remotePath,
                    TotalBytes = totalBytes,
                    ETag = etag,
                    ChunkSize = ChunkSize,
                    CompletedChunks = new HashSet<int>()
                };
                SaveChunkState(statePath, state);
            }

            long alreadyBytes = ComputeCompletedBytes(state.CompletedChunks, totalBytes, ChunkSize);
            onProgress(alreadyBytes, totalBytes, 0, null);

            var pending = new ConcurrentQueue<int>();
            for (int c = 0; c < totalChunks; c++)
            {
                if (!state.CompletedChunks.Contains(c))
                    pending.Enqueue(c);
            }

            var stateLock = new object();
            long inFlightWritten = 0;
            var speedSamples = new Queue<(DateTime Ts, long Bytes)>();
            var restartForChangedFile = false;

            using (SafeFileHandle handle = File.OpenHandle(
                partPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.ReadWrite,
                FileOptions.Asynchronous))
            {
                if (RandomAccess.GetLength(handle) != totalBytes)
                    RandomAccess.SetLength(handle, totalBytes);

                var workerCount = Math.Min(MaxParallelStreams, Math.Max(1, pending.Count));
                var sessionLock = new SemaphoreSlim(1, 1);
                var activeSession = session;
                var ownReplacedSessions = new List<AuraCloudSession>();

                async Task<AuraCloudSession> RefreshSessionAsync(AuraCloudSession failedSession)
                {
                    await sessionLock.WaitAsync(ct);
                    try
                    {
                        if (!ReferenceEquals(activeSession, failedSession))
                            return activeSession;

                        var freshBase = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
                        if (string.IsNullOrWhiteSpace(freshBase))
                            throw new InvalidOperationException("Не указан адрес веб-портала.");

                        var newSess = await _apiClient.OpenSessionAsync(freshBase, settings.Username, password, Timeout.InfiniteTimeSpan, ct);
                        ownReplacedSessions.Add(newSess);
                        activeSession = newSess;
                        return activeSession;
                    }
                    finally
                    {
                        sessionLock.Release();
                    }
                }

                var workers = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
                {
                    var buffer = new byte[ReadBufferSize];
                    while (pending.TryDequeue(out var chunkIndex))
                    {
                        ct.ThrowIfCancellationRequested();
                        var start = (long)chunkIndex * ChunkSize;
                        var end = Math.Min(totalBytes - 1, start + ChunkSize - 1);
                        var expectedChunkLen = end - start + 1;

                        long chunkWritten = 0;
                        for (int attempt = 0; attempt <= MaxChunkRetries; attempt++)
                        {
                            ct.ThrowIfCancellationRequested();
                            try
                            {
                                var currentSession = activeSession;
                                var reqStart = start + chunkWritten;
                                var downloadUrl = $"{currentSession.BaseUrl}/api/files/download?path={Uri.EscapeDataString(remotePath)}";
                                using var req = new HttpRequestMessage(HttpMethod.Get, downloadUrl);
                                req.Headers.Range = new RangeHeaderValue(reqStart, end);
                                if (!string.IsNullOrWhiteSpace(etag))
                                    req.Headers.TryAddWithoutValidation("If-Range", etag);

                                using var resp = await currentSession.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                                {
                                    currentSession = await RefreshSessionAsync(currentSession);
                                    using var retryReq = new HttpRequestMessage(HttpMethod.Get, $"{currentSession.BaseUrl}/api/files/download?path={Uri.EscapeDataString(remotePath)}");
                                    retryReq.Headers.Range = new RangeHeaderValue(reqStart, end);
                                    if (!string.IsNullOrWhiteSpace(etag))
                                        retryReq.Headers.TryAddWithoutValidation("If-Range", etag);
                                    using var retryResp = await currentSession.Http.SendAsync(retryReq, HttpCompletionOption.ResponseHeadersRead, ct);
                                    await StreamChunkResponseAsync(retryResp, handle, start, expectedChunkLen, buffer, () => chunkWritten, delta =>
                                    {
                                        chunkWritten += delta;
                                        Interlocked.Add(ref inFlightWritten, delta);
                                        ReportSpeed(alreadyBytes + Interlocked.Read(ref inFlightWritten), totalBytes, speedSamples, stateLock, onProgress, null);
                                    }, ct);
                                    break;
                                }

                                if (resp.StatusCode == HttpStatusCode.OK && !string.IsNullOrWhiteSpace(etag))
                                {
                                    restartForChangedFile = true;
                                    throw new RemoteFileModifiedException();
                                }

                                await StreamChunkResponseAsync(resp, handle, start, expectedChunkLen, buffer, () => chunkWritten, delta =>
                                {
                                    chunkWritten += delta;
                                    Interlocked.Add(ref inFlightWritten, delta);
                                    ReportSpeed(alreadyBytes + Interlocked.Read(ref inFlightWritten), totalBytes, speedSamples, stateLock, onProgress, null);
                                }, ct);

                                break;
                            }
                            catch (OperationCanceledException) { throw; }
                            catch (RemoteFileModifiedException) { throw; }
                            catch (Exception) when (attempt < MaxChunkRetries)
                            {
                                var delaySec = attempt switch
                                {
                                    0 => 2,
                                    1 => 4,
                                    2 => 8,
                                    3 => 15,
                                    _ => 30
                                };
                                ReportSpeed(
                                    alreadyBytes + Interlocked.Read(ref inFlightWritten),
                                    totalBytes,
                                    speedSamples,
                                    stateLock,
                                    onProgress,
                                    $"Ожидание сети ({attempt + 1}/{MaxChunkRetries})...");
                                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
                            }
                        }

                        lock (stateLock)
                        {
                            state.CompletedChunks.Add(chunkIndex);
                            SaveChunkState(statePath, state);
                        }
                    }
                }, ct)).ToArray();

                try
                {
                    await Task.WhenAll(workers);
                }
                catch (RemoteFileModifiedException) when (restartForChangedFile && resetAttempt == 0)
                {
                    TryDeleteFile(statePath);
                    TryDeleteFile(partPath);
                    continue;
                }
                finally
                {
                    foreach (var rs in ownReplacedSessions)
                        rs.Dispose();
                    sessionLock.Dispose();
                }
            }

            if (File.Exists(statePath))
                TryDeleteFile(statePath);

            File.Move(partPath, localTargetPath, overwrite: true);
            onProgress(totalBytes, totalBytes, 0, null);
            return;
        }
    }

    private static async Task StreamChunkResponseAsync(
        HttpResponseMessage resp,
        SafeFileHandle handle,
        long chunkStartOffset,
        long expectedChunkLen,
        byte[] buffer,
        Func<long> getChunkWritten,
        Action<int> onBytesWritten,
        CancellationToken ct)
    {
        if (resp.StatusCode != HttpStatusCode.PartialContent && resp.StatusCode != HttpStatusCode.OK)
            resp.EnsureSuccessStatusCode();

        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        while (true)
        {
            var currentWritten = getChunkWritten();
            var remaining = expectedChunkLen - currentWritten;
            if (remaining <= 0) break;

            var toRead = (int)Math.Min(buffer.Length, remaining);
            var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), ct);
            if (read == 0)
            {
                if (getChunkWritten() < expectedChunkLen)
                    throw new IOException("Поток скачивания оборвался раньше конца блока.");
                break;
            }

            await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, read), chunkStartOffset + currentWritten, ct);
            onBytesWritten(read);
        }
    }

    private static void ReportSpeed(
        long transferred,
        long totalBytes,
        Queue<(DateTime Ts, long Bytes)> samples,
        object gate,
        Action<long, long, double, string?> onProgress,
        string? note)
    {
        double speed = 0;
        var now = DateTime.UtcNow;
        lock (gate)
        {
            samples.Enqueue((now, transferred));
            while (samples.Count > 1 && (now - samples.Peek().Ts).TotalSeconds > 3.0)
                samples.Dequeue();

            if (samples.Count >= 2)
            {
                var first = samples.Peek();
                var dt = (now - first.Ts).TotalSeconds;
                if (dt > 0.25)
                    speed = Math.Max(0, (transferred - first.Bytes) / dt);
            }
        }

        onProgress(Math.Min(transferred, totalBytes), totalBytes, speed, note);
    }

    private static ChunkFileState? TryLoadChunkState(string statePath, string partPath, string remotePath, long totalBytes, string? etag, int chunkSize)
    {
        if (!File.Exists(statePath) || !File.Exists(partPath))
            return null;

        try
        {
            var json = File.ReadAllText(statePath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<ChunkFileState>(json);
            if (parsed is null) return null;
            if (!string.Equals(parsed.RemotePath, remotePath, StringComparison.Ordinal)) return null;
            if (parsed.TotalBytes != totalBytes || parsed.ChunkSize != chunkSize) return null;
            if (!string.Equals(parsed.ETag ?? "", etag ?? "", StringComparison.Ordinal)) return null;
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveChunkState(string statePath, ChunkFileState state)
    {
        var tmp = statePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state), Encoding.UTF8);
        File.Move(tmp, statePath, overwrite: true);
    }

    private static long ComputeCompletedBytes(HashSet<int> completedChunks, long totalBytes, int chunkSize)
    {
        if (completedChunks.Count == 0 || totalBytes <= 0) return 0;
        var lastIndex = (int)((totalBytes - 1) / chunkSize);
        long sum = 0;
        foreach (var idx in completedChunks)
        {
            if (idx < lastIndex)
                sum += chunkSize;
            else if (idx == lastIndex)
                sum += totalBytes - (long)lastIndex * chunkSize;
        }
        return Math.Min(sum, totalBytes);
    }

    private static void CleanupPartialArtifacts(DownloadTaskRecord task)
    {
        try
        {
            if (!task.IsDirectory)
            {
                TryDeleteFile(task.LocalTargetPath + PartSuffix);
                TryDeleteFile(task.LocalTargetPath + StateSuffix);
                return;
            }

            if (!Directory.Exists(task.LocalTargetPath)) return;
            foreach (var f in Directory.EnumerateFiles(task.LocalTargetPath, "*" + PartSuffix, SearchOption.AllDirectories))
                TryDeleteFile(f);
            foreach (var f in Directory.EnumerateFiles(task.LocalTargetPath, "*" + StateSuffix, SearchOption.AllDirectories))
                TryDeleteFile(f);
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static string NormalizeRemotePath(string raw)
    {
        var clean = raw.Replace('\\', '/').Trim();
        if (!clean.StartsWith('/')) clean = "/" + clean;
        return clean.Length > 1 ? clean.TrimEnd('/') : "/";
    }

    private static string SanitizeRelativeSegment(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private void LoadQueue()
    {
        try
        {
            if (!File.Exists(_queuePath)) return;
            var json = File.ReadAllText(_queuePath, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<DownloadTaskRecord>>(json);
            if (list is null) return;

            lock (_gate)
            {
                _tasks.Clear();
                foreach (var item in list)
                {
                    if (item.Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Queued)
                    {
                        item.Status = DownloadTaskStatus.Paused;
                        item.SpeedBytesPerSec = 0;
                        item.StatusNote = "Прервано — готово к докачке";
                    }
                    _tasks.Add(item);
                }
            }
        }
        catch { }
    }

    private void SaveQueueLocked()
    {
        try
        {
            var tmp = _queuePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_tasks, JsonOpts), Encoding.UTF8);
            File.Move(tmp, _queuePath, overwrite: true);
        }
        catch { }
    }

    private void NotifyChanged(bool force = false)
    {
        var now = DateTime.UtcNow;
        if (!force && (now - _lastUiNotifyUtc).TotalMilliseconds < 200)
            return;
        _lastUiNotifyUtc = now;
        TasksChanged?.Invoke();
    }

    private static DownloadTaskRecord CloneRecord(DownloadTaskRecord src) => new()
    {
        Id = src.Id,
        RemotePath = src.RemotePath,
        DisplayName = src.DisplayName,
        IsDirectory = src.IsDirectory,
        LocalTargetPath = src.LocalTargetPath,
        Status = src.Status,
        TotalBytes = src.TotalBytes,
        BytesTransferred = src.BytesTransferred,
        SpeedBytesPerSec = src.SpeedBytesPerSec,
        StatusNote = src.StatusNote,
        ErrorMessage = src.ErrorMessage,
        CreatedAtUtc = src.CreatedAtUtc,
        CompletedAtUtc = src.CompletedAtUtc
    };

    public void Dispose()
    {
        _disposed = true;
        try { _activeTaskCts?.Cancel(); } catch { }
        _activeTaskCts?.Dispose();
        _workerGate.Dispose();
    }

    private sealed class RemoteFileModifiedException : Exception { }

    private sealed class ChunkFileState
    {
        public string RemotePath { get; set; } = string.Empty;
        public long TotalBytes { get; set; }
        public string? ETag { get; set; }
        public int ChunkSize { get; set; }
        public HashSet<int> CompletedChunks { get; set; } = new();
    }
}
