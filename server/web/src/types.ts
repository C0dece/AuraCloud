export type ThemeMode = "dark" | "light" | "system";

export type NavSection =
  | "files"
  | "passwords"
  | "shares"
  | "connect"
  | "admin-users"
  | "admin-activity"
  | "admin-system";

export interface VirtualFolderDto {
  virtualPath: string;
  mappedPath: string;
  name?: string | null;
}

export interface DiskSpaceInfoDto {
  root: string;
  label: string;
  totalBytes: number;
  freeBytes: number;
  usedBytes: number;
  mounts: string[];
}

export interface MountPointDto {
  name: string;
  virtualPath: string;
  mappedPath: string;
  driveRoot: string;
  totalBytes: number;
  freeBytes: number;
}

export interface UserSessionInfo {
  username: string;
  isAdmin: boolean;
  homeDir: string;
  rootPermissions: string[];
  quotaSize: number;
  usedQuotaSize: number;
  description?: string | null;
  virtualFolders: VirtualFolderDto[];
}

export interface PublicEndpoints {
  webUrl: string;
  webDavUrl: string;
  sftpHost: string;
  sftpPort: number;
  lanHost?: string | null;
  lanWebUrl?: string | null;
}

export interface MeResponse {
  user: UserSessionInfo;
  endpoints: PublicEndpoints;
  version: string;
}

export type FileCategory =
  | "drive"
  | "folder"
  | "image"
  | "video"
  | "audio"
  | "pdf"
  | "text"
  | "archive"
  | "other";

export interface FileEntryDto {
  name: string;
  path: string;
  isDir: boolean;
  size: number;
  modifiedAt: string;
  mimeType: string;
  category: FileCategory;
}

export interface StorageStats {
  quotaSize: number;
  usedBytes: number;
  diskTotalBytes: number;
  diskFreeBytes: number;
  disks?: DiskSpaceInfoDto[];
  mounts?: MountPointDto[];
  version: string;
}

export interface ShareDto {
  id: string;
  name: string;
  paths: string[];
  scope: string[];
  expires_at?: number;
  max_tokens?: number;
  used_tokens?: number;
  has_password?: boolean;
  username?: string;
}

export interface DeviceProfileDto {
  connectUrl: string;
  qrSvg: string;
  profileJson: string;
  webUrl: string;
  webDavUrl: string;
  sftpHost: string;
  sftpPort: number;
  lanHost?: string | null;
  lanWebUrl?: string | null;
  username: string;
}

export interface AdminUserDto {
  username: string;
  status: number;
  homeDir: string;
  virtualFolders: VirtualFolderDto[];
  quotaSize: number;
  quotaGb: number;
  usedQuotaSize: number;
  permissions: string[];
  permissionPreset: "full" | "readwrite" | "readonly";
  isPortalAdmin: boolean;
  description?: string | null;
  hasVault?: boolean;
  hasRecoveryKey?: boolean;
  vaultRevision?: number;
}

export interface DefenderHostDto {
  id?: string;
  ip?: string;
  ban_time?: string;
  score?: number;
}

export interface ActiveConnectionDto {
  id?: string;
  username?: string;
  protocol?: string;
  remote_addr?: string;
  connection_time?: number;
}

export interface AdminActivityDto {
  sftpGoHealthy: boolean;
  serverVersion: string;
  storageRoot: string;
  diskTotalBytes: number;
  diskFreeBytes: number;
  disks?: DiskSpaceInfoDto[];
  connections: ActiveConnectionDto[];
  defender: DefenderHostDto[];
}

export interface UpdateCheckResult {
  currentVersion: string;
  updateAvailable: boolean;
  latestVersion?: string | null;
  notes?: string | null;
  downloadUrl?: string | null;
  size?: number | null;
  sha256?: string | null;
  signatureVerified: boolean;
  error?: string | null;
}

export interface ServerDriveDto {
  root: string;
  label: string;
  driveType: string;
  totalBytes: number;
  freeBytes: number;
}

export interface ServerBrowseDto {
  drives: ServerDriveDto[];
  currentPath: string;
  parentPath?: string | null;
  directories: Array<{ name: string; fullPath: string }>;
}
