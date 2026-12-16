using System.Text.Json.Serialization;

namespace AuraCloud.Server.Models;

public sealed class ServerConfig
{
    [JsonPropertyName("listenUrl")] public string ListenUrl { get; set; } = "http://127.0.0.1:18090";
    [JsonPropertyName("publicWebUrl")] public string PublicWebUrl { get; set; } = string.Empty;
    [JsonPropertyName("publicWebDavUrl")] public string PublicWebDavUrl { get; set; } = string.Empty;
    [JsonPropertyName("publicSftpHost")] public string PublicSftpHost { get; set; } = string.Empty;
    [JsonPropertyName("publicSftpPort")] public int PublicSftpPort { get; set; } = 2022;
    [JsonPropertyName("sftpGoApiUrl")] public string SftpGoApiUrl { get; set; } = "http://127.0.0.1:18080";
    [JsonPropertyName("sftpGoAdminUsername")] public string SftpGoAdminUsername { get; set; } = string.Empty;
    [JsonPropertyName("sftpGoAdminPassword")] public string SftpGoAdminPassword { get; set; } = string.Empty;
    [JsonPropertyName("storageRoot")] public string StorageRoot { get; set; } = @"D:\Storage";
    [JsonPropertyName("localLanHost")] public string LocalLanHost { get; set; } = string.Empty;
    [JsonPropertyName("caddyExe")] public string CaddyExe { get; set; } = string.Empty;
    [JsonPropertyName("caddyConfig")] public string CaddyConfig { get; set; } = string.Empty;
    [JsonPropertyName("caddyTaskName")] public string CaddyTaskName { get; set; } = string.Empty;
    [JsonPropertyName("adminUsers")] public List<string> AdminUsers { get; set; } = new();
    [JsonPropertyName("githubRepo")] public string GithubRepo { get; set; } = "C0dece/AuraCloud";
    [JsonPropertyName("updateChannel")] public string UpdateChannel { get; set; } = "stable";
    [JsonPropertyName("serviceName")] public string ServiceName { get; set; } = "AuraCloudServer";
    [JsonPropertyName("sessionSecret")] public string SessionSecret { get; set; } = string.Empty;
}

public sealed record LoginRequest(string Username, string Password);
public sealed record MkdirRequest(string Path);
public sealed record RenameRequest(string FromPath, string ToPath);
public sealed record CopyRequest(string FromPath, string ToPath);
public sealed record CreateShareRequest(
    string Name,
    List<string> Paths,
    List<string> Scope,
    string? Password,
    long? ExpiresAtUnixMs,
    int? MaxTokens);

public sealed record AdminCreateUserRequest(
    string Username,
    string Password,
    string? HomeDir,
    long QuotaGb,
    string PermissionPreset,
    bool IsPortalAdmin,
    string? Description);

public sealed record AdminUpdateUserRequest(
    string? NewUsername,
    int Status,
    string? Password,
    string? HomeDir,
    long QuotaGb,
    string PermissionPreset,
    bool IsPortalAdmin,
    string? Description);

public sealed record UserSessionInfo(
    string Username,
    bool IsAdmin,
    string HomeDir,
    List<string> RootPermissions,
    long QuotaSize,
    long UsedQuotaSize,
    string? Description);

public sealed record FileEntryDto(
    string Name,
    string Path,
    bool IsDir,
    long Size,
    DateTimeOffset ModifiedAt,
    string MimeType,
    string Category);
