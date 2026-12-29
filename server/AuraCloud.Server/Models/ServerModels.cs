using System;
using System.Collections.Generic;
using System.Text.Json;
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
    [JsonPropertyName("vaultRecoverySecret")] public string VaultRecoverySecret { get; set; } = string.Empty;
    [JsonPropertyName("dataDir")] public string DataDir { get; set; } = string.Empty;
}

public sealed record LoginRequest(string? Username, string? Email, string Password);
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

public sealed record VirtualFolderDto(
    string VirtualPath,
    string MappedPath,
    string? Name = null);

public sealed record DiskSpaceInfoDto(
    string Root,
    string Label,
    long TotalBytes,
    long FreeBytes,
    long UsedBytes,
    List<string> Mounts);

public sealed record MountPointDto(
    string Name,
    string VirtualPath,
    string MappedPath,
    string DriveRoot,
    long TotalBytes,
    long FreeBytes);

public sealed record AdminCreateUserRequest(
    string Username,
    string Password,
    string? HomeDir,
    long QuotaGb,
    string PermissionPreset,
    bool IsPortalAdmin,
    string? Description,
    List<VirtualFolderDto>? VirtualFolders = null,
    string? VaultMasterPassword = null);

public sealed record AdminUpdateUserRequest(
    string? NewUsername,
    int Status,
    string? Password,
    string? HomeDir,
    long QuotaGb,
    string PermissionPreset,
    bool IsPortalAdmin,
    string? Description,
    List<VirtualFolderDto>? VirtualFolders = null,
    string? VaultMasterPassword = null);

public sealed record AdminVaultMasterPasswordRequest(string NewMasterPassword);
public sealed record VaultRecoverySyncRequest(string Passphrase);

public sealed record UserSessionInfo(
    string Username,
    bool IsAdmin,
    string HomeDir,
    List<string> RootPermissions,
    long QuotaSize,
    long UsedQuotaSize,
    string? Description,
    List<VirtualFolderDto> VirtualFolders);

public sealed record FileEntryDto(
    string Name,
    string Path,
    bool IsDir,
    long Size,
    DateTimeOffset ModifiedAt,
    string MimeType,
    string Category);

public sealed record ServerDriveDto(
    string Root,
    string Label,
    string DriveType,
    long TotalBytes,
    long FreeBytes);

public sealed record ServerBrowseDirDto(
    string Name,
    string FullPath);

public sealed record UpdateStorageRootRequest(
    string StorageRoot,
    string Mode,
    string? TargetUsername);

public sealed record UserFolderAssignment(
    string Username,
    string HomeDir,
    List<VirtualFolderDto>? VirtualFolders = null);

public sealed class SyncStateDocument
{
    [JsonPropertyName("manifest")] public JsonElement? Manifest { get; set; }
    [JsonPropertyName("slots")] public Dictionary<string, string> Slots { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    [JsonPropertyName("revision")] public long Revision { get; set; }
    [JsonPropertyName("updatedUtc")] public DateTimeOffset? UpdatedUtc { get; set; }
}

public sealed class VaultStateRequest
{
    [JsonPropertyName("envelope")] public JsonElement? Envelope { get; set; }
    [JsonPropertyName("expectedRevision")] public long? ExpectedRevision { get; set; }
    [JsonPropertyName("deviceId")] public string? DeviceId { get; set; }
    [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }
    [JsonPropertyName("recoveryPassphrase")] public string? RecoveryPassphrase { get; set; }
}

public sealed class VaultStateDocument
{
    [JsonPropertyName("envelope")] public JsonElement? Envelope { get; set; }
    [JsonPropertyName("revision")] public long Revision { get; set; }
    [JsonPropertyName("updatedUtc")] public DateTimeOffset? UpdatedUtc { get; set; }
    [JsonPropertyName("lastWriterDeviceId")] public string? LastWriterDeviceId { get; set; }
    [JsonPropertyName("lastWriterDeviceName")] public string? LastWriterDeviceName { get; set; }
}

public sealed record UpdateUserFoldersRequest(
    List<UserFolderAssignment> Assignments,
    string? DefaultStorageRoot);

public sealed record LocalVaultTokenRequest(
    string Username,
    string SessionSecret);
