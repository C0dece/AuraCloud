import type {
  AdminActivityDto,
  AdminUserDto,
  DeviceProfileDto,
  DiskSpaceInfoDto,
  FileEntryDto,
  MeResponse,
  ServerBrowseDto,
  ShareDto,
  StorageStats,
  UpdateCheckResult,
  UserSessionInfo,
  VirtualFolderDto
} from "./types";

async function request<T>(url: string, init?: RequestInit): Promise<T> {
  const resp = await fetch(url, {
    credentials: "include",
    ...init,
    headers: {
      ...(init?.body && !(init.body instanceof FormData) ? { "Content-Type": "application/json" } : {}),
      ...(init?.headers ?? {})
    }
  });

  if (resp.status === 401) {
    throw new UnauthorizedError();
  }

  const text = await resp.text();
  let parsed: unknown = null;
  if (text) {
    try {
      parsed = JSON.parse(text);
    } catch {
      parsed = { error: text };
    }
  }

  if (!resp.ok) {
    const msg =
      typeof parsed === "object" && parsed !== null && "error" in parsed && typeof (parsed as { error?: string }).error === "string"
        ? (parsed as { error: string }).error
        : `Ошибка запроса (${resp.status})`;
    throw new Error(msg);
  }

  return parsed as T;
}

export class UnauthorizedError extends Error {
  constructor() {
    super("Требуется авторизация.");
  }
}

export const api = {
  login: (username: string, password: string) =>
    request<{ user: UserSessionInfo }>("/api/auth/login", {
      method: "POST",
      body: JSON.stringify({ username, password })
    }),

  logout: () => request<{ ok: boolean }>("/api/auth/logout", { method: "POST" }),

  me: () => request<MeResponse>("/api/auth/me"),

  getVaultRevision: () =>
    request<{ hasVault: boolean; revision: number; updatedUtc?: string | null }>("/api/vault/rev"),

  getVaultState: () =>
    request<{
      envelope?: import("./vaultCrypto").EncryptedEnvelope | null;
      revision: number;
      updatedUtc?: string | null;
      lastWriterDeviceId?: string | null;
      lastWriterDeviceName?: string | null;
    }>("/api/vault/state"),

  putVaultState: async (payload: {
    envelope: import("./vaultCrypto").EncryptedEnvelope;
    expectedRevision?: number;
    deviceId?: string;
    deviceName?: string;
    recoveryPassphrase?: string;
  }) => {
    const resp = await fetch("/api/vault/state", {
      credentials: "include",
      method: "PUT",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify(payload)
    });
    if (resp.status === 401) throw new UnauthorizedError();
    const data = await resp.json().catch(() => ({}));
    if (resp.status === 409) {
      return { conflict: true as const, current: data.current };
    }
    if (!resp.ok) {
      throw new Error(typeof data?.error === "string" ? data.error : `Ошибка сохранения (${resp.status})`);
    }
    return { conflict: false as const, revision: data.revision as number, updatedUtc: data.updatedUtc as string };
  },

  syncVaultRecovery: (passphrase: string) =>
    request<{ ok: boolean }>("/api/vault/recovery-sync", {
      method: "POST",
      body: JSON.stringify({ passphrase })
    }),

  resetVaultState: () =>
    request<{ ok: boolean }>("/api/vault/state", { method: "DELETE" }),

  listFiles: (path: string, q?: string, recursive?: boolean) => {
    const params = new URLSearchParams({ path });
    if (q) params.set("q", q);
    if (recursive) params.set("recursive", "1");
    return request<{ currentPath: string; items: FileEntryDto[] }>(`/api/files/list?${params}`);
  },

  mkdir: (path: string) =>
    request<{ ok: boolean; path: string }>("/api/files/mkdir", {
      method: "POST",
      body: JSON.stringify({ path })
    }),

  rename: (fromPath: string, toPath: string) =>
    request<{ ok: boolean; path: string }>("/api/files/rename", {
      method: "POST",
      body: JSON.stringify({ fromPath, toPath })
    }),

  copy: (fromPath: string, toPath: string) =>
    request<{ ok: boolean; path: string }>("/api/files/copy", {
      method: "POST",
      body: JSON.stringify({ fromPath, toPath })
    }),

  deleteItem: (path: string) =>
    request<{ ok: boolean }>(`/api/files/item?${new URLSearchParams({ path })}`, {
      method: "DELETE"
    }),

  downloadUrl: (path: string, inline = false) =>
    `/api/files/download?${new URLSearchParams({ path, ...(inline ? { inline: "1" } : {}) })}`,

  downloadZip: async (paths: string[], onProgress?: (percent: number) => void) => {
    const prep = await request<{
      jobId: string;
      status: string;
      totalBytes: number;
      processedBytes: number;
      fileName: string;
    }>("/api/files/download-zip/prepare", {
      method: "POST",
      body: JSON.stringify({ paths })
    });

    onProgress?.(0);
    let status = prep.status;
    let fileName = prep.fileName || "auracloud-archive.zip";

    while (status === "preparing") {
      await new Promise((r) => setTimeout(r, 400));
      const st = await request<{
        jobId: string;
        status: string;
        totalBytes: number;
        processedBytes: number;
        fileName: string;
        error?: string | null;
      }>(`/api/files/download-zip/status/${encodeURIComponent(prep.jobId)}`);

      status = st.status;
      if (st.fileName) fileName = st.fileName;
      if (st.totalBytes > 0) {
        onProgress?.(Math.min(99, Math.round((st.processedBytes / st.totalBytes) * 100)));
      }
      if (status === "failed") {
        throw new Error(st.error || "Не удалось сформировать ZIP-архив.");
      }
    }

    onProgress?.(100);
    const a = document.createElement("a");
    a.href = `/api/files/download-zip/file/${encodeURIComponent(prep.jobId)}`;
    a.download = fileName;
    document.body.appendChild(a);
    a.click();
    a.remove();
  },

  uploadFiles: (
    targetDir: string,
    items: Array<{ file: File; relativePath?: string }>,
    onProgress?: (percent: number) => void
  ): Promise<{ ok: boolean; uploaded: string[] }> =>
    new Promise((resolve, reject) => {
      const form = new FormData();
      for (const item of items) {
        form.append("relativePath", item.relativePath || item.file.webkitRelativePath || item.file.name);
        form.append("files", item.file, item.file.name);
      }

      const xhr = new XMLHttpRequest();
      xhr.open("POST", `/api/files/upload?${new URLSearchParams({ path: targetDir })}`);
      xhr.withCredentials = true;

      xhr.upload.onprogress = (ev) => {
        if (ev.lengthComputable && onProgress) {
          onProgress(Math.round((ev.loaded / ev.total) * 100));
        }
      };

      xhr.onload = () => {
        if (xhr.status >= 200 && xhr.status < 300) {
          try {
            resolve(JSON.parse(xhr.responseText));
          } catch {
            resolve({ ok: true, uploaded: [] });
          }
        } else {
          try {
            const err = JSON.parse(xhr.responseText);
            reject(new Error(err.error || `Ошибка загрузки (${xhr.status})`));
          } catch {
            reject(new Error(`Ошибка загрузки (${xhr.status})`));
          }
        }
      };
      xhr.onerror = () => reject(new Error("Сетевая ошибка при загрузке файлов."));
      xhr.send(form);
    }),

  storageStats: () => request<StorageStats>("/api/storage/stats"),

  listShares: () => request<{ publicBaseUrl: string; shares: ShareDto[] }>("/api/shares"),

  createShare: (payload: {
    name: string;
    paths: string[];
    scope: string[];
    password?: string;
    expiresAtUnixMs?: number;
    maxTokens?: number;
  }) =>
    request<{ publicBaseUrl: string; share: ShareDto }>("/api/shares", {
      method: "POST",
      body: JSON.stringify(payload)
    }),

  deleteShare: (id: string) => request<{ ok: boolean }>(`/api/shares/${encodeURIComponent(id)}`, { method: "DELETE" }),

  deviceProfile: (username?: string) => {
    const q = username ? `?username=${encodeURIComponent(username)}` : "";
    return request<DeviceProfileDto>(`/api/device/profile${q}`);
  },

  adminListUsers: () => request<{ users: AdminUserDto[] }>("/api/admin/users"),

  adminCreateUser: (payload: {
    username: string;
    password: string;
    vaultMasterPassword?: string;
    homeDir?: string;
    quotaGb: number;
    permissionPreset: string;
    isPortalAdmin: boolean;
    description?: string;
    virtualFolders?: VirtualFolderDto[];
  }) =>
    request<{ ok: boolean; username: string }>("/api/admin/users", {
      method: "POST",
      body: JSON.stringify(payload)
    }),

  adminUpdateUser: (
    username: string,
    payload: {
      newUsername?: string;
      status: number;
      password?: string;
      vaultMasterPassword?: string;
      homeDir?: string;
      quotaGb: number;
      permissionPreset: string;
      isPortalAdmin: boolean;
      description?: string;
      virtualFolders?: VirtualFolderDto[];
    }
  ) =>
    request<{ ok: boolean; username: string }>(`/api/admin/users/${encodeURIComponent(username)}`, {
      method: "PUT",
      body: JSON.stringify(payload)
    }),

  adminResetUserVault: (username: string) =>
    request<{ ok: boolean }>(`/api/admin/users/${encodeURIComponent(username)}/vault`, { method: "DELETE" }),

  adminDeleteUser: (username: string) =>
    request<{ ok: boolean }>(`/api/admin/users/${encodeURIComponent(username)}`, { method: "DELETE" }),

  adminActivity: () => request<AdminActivityDto>("/api/admin/activity"),

  adminUnbanIp: (ip: string) =>
    request<{ ok: boolean }>(`/api/admin/defender/${encodeURIComponent(ip)}`, { method: "DELETE" }),

  adminCheckUpdates: () => request<UpdateCheckResult>("/api/admin/updates/check"),

  adminApplyUpdates: () =>
    request<{ started: boolean; message: string }>("/api/admin/updates/apply", { method: "POST" }),

  adminBrowseStorage: (path?: string) => {
    const q = path ? `?path=${encodeURIComponent(path)}` : "";
    return request<ServerBrowseDto>(`/api/admin/storage/browse${q}`);
  },

  adminUpdateStorageRoot: (payload: { storageRoot: string; mode: "direct" | "subfolders" | "root_only"; targetUsername?: string }) =>
    request<{ ok: boolean; storageRoot: string; updatedUsers: number; diskTotalBytes: number; diskFreeBytes: number }>(
      "/api/admin/storage/root",
      {
        method: "POST",
        body: JSON.stringify(payload)
      }
    ),

  adminUpdateUserFolders: (payload: {
    assignments: Array<{ username: string; homeDir: string; virtualFolders?: VirtualFolderDto[] }>;
    defaultStorageRoot?: string;
  }) =>
    request<{
      ok: boolean;
      storageRoot: string;
      updatedUsers: number;
      diskTotalBytes: number;
      diskFreeBytes: number;
      disks?: DiskSpaceInfoDto[];
    }>(
      "/api/admin/storage/user-folders",
      {
        method: "POST",
        body: JSON.stringify(payload)
      }
    )
};

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return "0 Б";
  const units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 10 || idx === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[idx]}`;
}

export function formatDate(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return "—";
  return d.toLocaleString("ru-RU", {
    day: "2-digit",
    month: "2-digit",
    year: "numeric",
    hour: "2-digit",
    minute: "2-digit"
  });
}
