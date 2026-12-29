namespace AuraCloud.Models;

public enum MountProtocol
{
    Sftp = 0,
    WebDav = 1
}

public enum ConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Error
}

public enum ThemePreference
{
    Dark = 0,
    Light = 1,
    System = 2
}

public sealed class ExtraMountBinding
{
    public string VirtualPath { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string DriveLetter { get; set; } = string.Empty;
    public bool Enabled { get; set; }
}

public enum OfflineMirrorState
{
    Idle = 0,
    Syncing = 1,
    Pending = 2,
    Offline = 3,
    Error = 4
}

public sealed class OfflineMirrorPair
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public string RemotePath { get; set; } = "/";
    public string LocalPath { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public bool RealtimeEnabled { get; set; } = true;
    public bool Initialized { get; set; }
    public bool PendingLocalChanges { get; set; }
    public DateTime? LastSyncUtc { get; set; }
}

public sealed class ServerDiskStat
{
    public string Root { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
    public long UsedBytes { get; init; }
    public List<string> Mounts { get; init; } = new();
}

public sealed class ServerMountPoint
{
    public string Name { get; init; } = string.Empty;
    public string VirtualPath { get; init; } = "/";
    public string MappedPath { get; init; } = string.Empty;
    public string DriveRoot { get; init; } = string.Empty;
    public long TotalBytes { get; init; }
    public long FreeBytes { get; init; }
}

public sealed class AppSettings
{
    public string CloudApiUrl { get; set; } = string.Empty;
    public string LanWebUrl { get; set; } = string.Empty;
    public MountProtocol Protocol { get; set; } = MountProtocol.Sftp;
    public string SftpHost { get; set; } = string.Empty;
    public string LanHost { get; set; } = string.Empty;
    public int SftpPort { get; set; } = 2022;
    public string WebDavUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string DriveLetter { get; set; } = "Z:";
    public List<ExtraMountBinding> ExtraMounts { get; set; } = new();
    public List<OfflineMirrorPair> OfflineMirrors { get; set; } = new();
    public bool AutoConnectOnStart { get; set; } = false;
    public bool PreferLan { get; set; } = true;
    public bool IsAuthenticated { get; set; } = false;
    public string VfsCacheMode { get; set; } = "full";
    public int VfsCacheMaxSizeGb { get; set; } = 25;
    public string VfsCacheDir { get; set; } = string.Empty;
    public bool ExplorerContextMenuEnabled { get; set; } = true;
    public string DefaultDownloadDir { get; set; } = string.Empty;
    public ThemePreference Theme { get; set; } = ThemePreference.Dark;
    public string GithubRepo { get; set; } = "C0dece/AuraCloud";
    public string UpdateChannel { get; set; } = "stable";
    public bool GlobalHotkeyEnabled { get; set; } = true;
    public string GlobalHotkeyGesture { get; set; } = "Ctrl+Alt+P";
    public bool AutoClearClipboard { get; set; } = true;
}

public sealed class DriveOption
{
    public string Letter { get; }
    public bool IsBusy { get; }
    public string Label { get; }

    public DriveOption(string letter, bool isBusy, string? busyReason = null)
    {
        Letter = letter;
        IsBusy = isBusy;
        Label = isBusy
            ? string.IsNullOrWhiteSpace(busyReason) ? $"{letter} (занят)" : $"{letter} (занят: {busyReason})"
            : $"{letter} (свободен)";
    }

    public override string ToString() => Label;
}

public sealed class StorageStats
{
    public long TotalBytes { get; init; }
    public long UsedBytes { get; init; }
    public long FreeBytes { get; init; }
    public string Source { get; init; } = string.Empty;
    public string? UserDescription { get; init; }
    public bool ApiReachable { get; init; }
    public List<ServerDiskStat> Disks { get; init; } = new();
    public List<ServerMountPoint> Mounts { get; init; } = new();
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
}

public sealed record ParsedConnectProfile(
    string? WebUrl,
    string? LanWebUrl,
    string? WebDavUrl,
    string? SftpHost,
    string? LanHost,
    int? SftpPort,
    string? Username);

public sealed record ClientUpdateInfo(
    string CurrentVersion,
    bool UpdateAvailable,
    string? LatestVersion,
    string? Notes,
    string? DownloadUrl,
    long? Size,
    string? Sha256,
    bool SignatureVerified,
    string? Error);

public enum DownloadTaskStatus
{
    Queued = 0,
    Downloading = 1,
    Paused = 2,
    Completed = 3,
    Failed = 4,
    Canceled = 5
}

public sealed class DownloadTaskRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string RemotePath { get; set; } = "/";
    public string DisplayName { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public string LocalTargetPath { get; set; } = string.Empty;
    public DownloadTaskStatus Status { get; set; } = DownloadTaskStatus.Queued;
    public long TotalBytes { get; set; }
    public long BytesTransferred { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public string? StatusNote { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
}
