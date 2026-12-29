using System.Collections.Concurrent;
using System.IO.Compression;
using AuraCloud.Server.Models;

namespace AuraCloud.Server.Services;

public sealed class ZipJobStatus
{
    public string JobId { get; init; } = string.Empty;
    public string Username { get; init; } = string.Empty;
    public string FileName { get; init; } = "auracloud-archive.zip";
    public string ZipFilePath { get; init; } = string.Empty;
    public string Status { get; set; } = "preparing"; // preparing | ready | failed
    public long TotalBytes { get; set; }
    public long ProcessedBytes { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedUtc { get; init; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; init; } = DateTime.UtcNow.AddHours(6);
}

/// <summary>
/// Prepares ZIP archives on disk in the background so web clients can download them
/// natively without buffering into browser RAM and with full HTTP Range resume support.
/// </summary>
public sealed class ZipDownloadService : IDisposable
{
    private const int ZipBuffer = 262144;
    private static readonly TimeSpan JobTtl = TimeSpan.FromHours(6);

    private readonly string _tempDir;
    private readonly ConcurrentDictionary<string, ZipJobStatus> _jobs = new();
    private readonly CancellationTokenSource _shutdownCts = new();

    public ZipDownloadService(ServerConfig config)
    {
        var storageFull = Path.GetFullPath(config.StorageRoot);
        var parent = Path.GetDirectoryName(storageFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        _tempDir = !string.IsNullOrWhiteSpace(parent)
            ? Path.Combine(parent, ".auracloud-temp-zips")
            : Path.Combine(AppContext.BaseDirectory, "temp-zips");

        Directory.CreateDirectory(_tempDir);
        CleanupStaleOnDisk();
    }

    public static CompressionLevel PickZipLevel(string filePath)
    {
        var ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif" or ".avif"
            or ".mp4" or ".mkv" or ".mov" or ".avi" or ".webm"
            or ".mp3" or ".aac" or ".ogg" or ".flac" or ".m4a"
            or ".zip" or ".rar" or ".7z" or ".gz" or ".xz" or ".zst"
            or ".pdf" or ".docx" or ".xlsx" or ".pptx"
            ? CompressionLevel.NoCompression
            : CompressionLevel.Fastest;
    }

    public static async Task WriteZipArchiveAsync(
        Stream outputStream,
        IReadOnlyList<string> resolvedPaths,
        Action<long>? onBytesCopied,
        CancellationToken ct)
    {
        await using var bufferedOut = new BufferedStream(outputStream, ZipBuffer);
        using (var archive = new ZipArchive(bufferedOut, ZipArchiveMode.Create, leaveOpen: true))
        {
            var copyBuf = new byte[ZipBuffer];
            foreach (var full in resolvedPaths)
            {
                if (File.Exists(full))
                {
                    await AddFileEntryAsync(archive, full, Path.GetFileName(full), copyBuf, onBytesCopied, ct);
                }
                else if (Directory.Exists(full))
                {
                    var rootName = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                    var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true };
                    foreach (var file in Directory.EnumerateFiles(full, "*", opts))
                    {
                        if (file.Contains("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase) ||
                            file.Contains("System Volume Information", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var rel = Path.GetRelativePath(full, file).Replace('\\', '/');
                        var entryName = string.IsNullOrEmpty(rootName) ? rel : $"{rootName}/{rel}";
                        await AddFileEntryAsync(archive, file, entryName, copyBuf, onBytesCopied, ct);
                    }
                }
            }
        }
        await bufferedOut.FlushAsync(ct);
    }

    private static async Task AddFileEntryAsync(
        ZipArchive archive,
        string sourceFile,
        string entryName,
        byte[] copyBuf,
        Action<long>? onBytesCopied,
        CancellationToken ct)
    {
        var entry = archive.CreateEntry(entryName, PickZipLevel(sourceFile));
        await using var es = entry.Open();
        await using var fs = new FileStream(
            sourceFile,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            ZipBuffer,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        int read;
        while ((read = await fs.ReadAsync(copyBuf.AsMemory(0, copyBuf.Length), ct)) > 0)
        {
            await es.WriteAsync(copyBuf.AsMemory(0, read), ct);
            onBytesCopied?.Invoke(read);
        }
    }

    public ZipJobStatus StartPrepare(string username, IReadOnlyList<string> resolvedPaths, string archiveFileName)
    {
        CleanupExpiredJobs();

        long totalBytes = 0;
        foreach (var full in resolvedPaths)
        {
            if (File.Exists(full))
            {
                try { totalBytes += new FileInfo(full).Length; } catch { }
            }
            else if (Directory.Exists(full))
            {
                foreach (var f in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                {
                    try { totalBytes += new FileInfo(f).Length; } catch { }
                }
            }
        }

        var jobId = Guid.NewGuid().ToString("N");
        var zipPath = Path.Combine(_tempDir, $"{jobId}.zip");
        var safeName = string.IsNullOrWhiteSpace(archiveFileName) ? "auracloud-archive.zip" : archiveFileName;
        if (!safeName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            safeName += ".zip";

        var job = new ZipJobStatus
        {
            JobId = jobId,
            Username = username,
            FileName = safeName,
            ZipFilePath = zipPath,
            Status = "preparing",
            TotalBytes = totalBytes,
            ProcessedBytes = 0,
            CreatedUtc = DateTime.UtcNow,
            ExpiresUtc = DateTime.UtcNow.Add(JobTtl)
        };
        _jobs[jobId] = job;

        var ct = _shutdownCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(_tempDir);
                var tmpPath = zipPath + ".building";
                await using (var outStream = new FileStream(
                    tmpPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    ZipBuffer,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    long processed = 0;
                    await WriteZipArchiveAsync(outStream, resolvedPaths, delta =>
                    {
                        processed += delta;
                        job.ProcessedBytes = processed;
                    }, ct);
                }

                File.Move(tmpPath, zipPath, overwrite: true);
                job.ProcessedBytes = job.TotalBytes;
                job.Status = "ready";
            }
            catch (Exception ex)
            {
                job.Status = "failed";
                job.Error = ex.Message;
                TryDelete(zipPath);
                TryDelete(zipPath + ".building");
            }
        }, ct);

        return job;
    }

    public ZipJobStatus? GetJobForUser(string jobId, string username)
    {
        if (!_jobs.TryGetValue(jobId, out var job))
            return null;
        if (!string.Equals(job.Username, username, StringComparison.OrdinalIgnoreCase))
            return null;
        if (job.ExpiresUtc < DateTime.UtcNow)
        {
            RemoveJob(jobId);
            return null;
        }
        return job;
    }

    private void CleanupExpiredJobs()
    {
        var now = DateTime.UtcNow;
        foreach (var kv in _jobs)
        {
            if (kv.Value.ExpiresUtc < now)
                RemoveJob(kv.Key);
        }
    }

    private void RemoveJob(string jobId)
    {
        if (_jobs.TryRemove(jobId, out var job))
        {
            TryDelete(job.ZipFilePath);
            TryDelete(job.ZipFilePath + ".building");
        }
    }

    private void CleanupStaleOnDisk()
    {
        try
        {
            if (!Directory.Exists(_tempDir)) return;
            var cutoff = DateTime.UtcNow.Subtract(JobTtl);
            foreach (var file in Directory.EnumerateFiles(_tempDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) < cutoff || file.EndsWith(".building", StringComparison.OrdinalIgnoreCase))
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    public void Dispose()
    {
        _shutdownCts.Cancel();
        _shutdownCts.Dispose();
    }
}
