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
    public bool AutoConnectOnStart { get; set; } = false;
    public bool PreferLan { get; set; } = true;
    public string VfsCacheMode { get; set; } = "writes";
    public ThemePreference Theme { get; set; } = ThemePreference.Dark;
    public string GithubRepo { get; set; } = "C0dece/AuraCloud";
    public string UpdateChannel { get; set; } = "stable";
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
