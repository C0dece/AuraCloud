import type {
  AdminActivityDto,
  AdminUserDto,
  DeviceProfileDto,
  FileEntryDto,
  MeResponse,
  ShareDto,
  StorageStats,
  UpdateCheckResult,
  UserSessionInfo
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

  downloadZip: async (paths: string[]) => {
    const resp = await fetch("/api/files/download-zip", {
      method: "POST",
      credentials: "include",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ paths })
    });
    if (!resp.ok) {
      throw new Error("Не удалось сформировать ZIP-архив.");
    }
    const blob = await resp.blob();
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = paths.length === 1 ? `${paths[0].split("/").filter(Boolean).pop() || "archive"}.zip` : "auracloud-archive.zip";
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 5000);
  },

  uploadFiles: (
    targetDir: string,
    items: Array<{ file: File; relativePath?: string }>,
    onProgress?: (percent: number) => void
  ): Promise<{ ok: boolean; uploaded: string[] }> =>
    new Promise((resolve, reject) => {
      const form = new FormData();
      for (const item of items) {
        form.append("files", item.file, item.file.name);
        form.append("relativePath", item.relativePath || item.file.webkitRelativePath || item.file.name);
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

  deviceProfile: () => request<DeviceProfileDto>("/api/device/profile"),

  adminListUsers: () => request<{ users: AdminUserDto[] }>("/api/admin/users"),

  adminCreateUser: (payload: {
    username: string;
    password: string;
    homeDir?: string;
    quotaGb: number;
    permissionPreset: string;
    isPortalAdmin: boolean;
    description?: string;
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
      homeDir?: string;
      quotaGb: number;
      permissionPreset: string;
      isPortalAdmin: boolean;
      description?: string;
    }
  ) =>
    request<{ ok: boolean }>(`/api/admin/users/${encodeURIComponent(username)}`, {
      method: "PUT",
      body: JSON.stringify(payload)
    }),

  adminDeleteUser: (username: string) =>
    request<{ ok: boolean }>(`/api/admin/users/${encodeURIComponent(username)}`, { method: "DELETE" }),

  adminActivity: () => request<AdminActivityDto>("/api/admin/activity"),

  adminUnbanIp: (ip: string) =>
    request<{ ok: boolean }>(`/api/admin/defender/${encodeURIComponent(ip)}`, { method: "DELETE" }),

  adminCheckUpdates: () => request<UpdateCheckResult>("/api/admin/updates/check"),

  adminApplyUpdates: () =>
    request<{ started: boolean; message: string }>("/api/admin/updates/apply", { method: "POST" })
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
