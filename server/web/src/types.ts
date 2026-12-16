export type ThemeMode = "dark" | "light" | "system";

export type NavSection =
  | "files"
  | "shares"
  | "connect"
  | "admin-users"
  | "admin-activity"
  | "admin-system";

export interface UserSessionInfo {
  username: string;
  isAdmin: boolean;
  homeDir: string;
  rootPermissions: string[];
  quotaSize: number;
  usedQuotaSize: number;
  description?: string | null;
}

export interface PublicEndpoints {
  webUrl: string;
  webDavUrl: string;
  sftpHost: string;
  sftpPort: number;
}

export interface MeResponse {
  user: UserSessionInfo;
  endpoints: PublicEndpoints;
  version: string;
}

export type FileCategory =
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
  quotaSize: number;
  quotaGb: number;
  usedQuotaSize: number;
  permissions: string[];
  permissionPreset: "full" | "readwrite" | "readonly";
  isPortalAdmin: boolean;
  description?: string | null;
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
