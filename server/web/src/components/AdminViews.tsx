import { useEffect, useState } from "react";
import {
  ArrowUp,
  Copy,
  DownloadCloud,
  Folder,
  FolderOpen,
  HardDrive,
  Pencil,
  Plus,
  Power,
  QrCode,
  RefreshCw,
  ShieldAlert,
  ShieldCheck,
  Trash2,
  UserPlus,
  X
} from "lucide-react";
import { api, formatBytes } from "../api";
import type {
  AdminActivityDto,
  AdminUserDto,
  DeviceProfileDto,
  ServerBrowseDto,
  ServerDriveDto,
  UpdateCheckResult,
  VirtualFolderDto
} from "../types";

function ServerFolderPickerModal({
  initialPath,
  onSelect,
  onClose
}: {
  initialPath?: string;
  onSelect: (path: string) => void;
  onClose: () => void;
}) {
  const [data, setData] = useState<ServerBrowseDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [err, setErr] = useState<string | null>(null);

  const loadPath = async (p?: string) => {
    setLoading(true);
    setErr(null);
    try {
      const res = await api.adminBrowseStorage(p);
      setData(res);
    } catch (e) {
      setErr(e instanceof Error ? e.message : "Не удалось открыть каталог на сервере.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadPath(initialPath);
  }, [initialPath]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div
        className="modal-box"
        style={{ width: "min(94vw, 560px)" }}
        role="dialog"
        aria-modal="true"
        aria-labelledby="folder-picker-title"
        onClick={(e) => e.stopPropagation()}
      >
        <div className="modal-head">
          <h3 id="folder-picker-title" style={{ margin: 0, fontSize: 16 }}>
            Выбор папки или диска на сервере
          </h3>
          <button className="btn btn-icon btn-sm" onClick={onClose} aria-label="Закрыть">
            <X size={15} />
          </button>
        </div>

        <div className="modal-body" style={{ display: "flex", flexDirection: "column", gap: 12 }}>
          {data && (
            <>
              <div>
                <div className="field-label" style={{ marginBottom: 6 }}>Диски сервера</div>
                <div className="toolbar-group">
                  {data.drives.map((d) => {
                    const active = data.currentPath.toLowerCase().startsWith(d.root.toLowerCase());
                    return (
                      <button
                        key={d.root}
                        type="button"
                        className={`btn btn-sm ${active ? "btn-primary" : ""}`}
                        onClick={() => void loadPath(d.root)}
                      >
                        <HardDrive size={13} /> {d.label} · {formatBytes(d.freeBytes)} своб.
                      </button>
                    );
                  })}
                </div>
              </div>

              <div className="kv-row" style={{ gap: 8 }}>
                <div className="kv-info">
                  <span className="kv-label">Выбранный путь</span>
                  <span className="kv-value mono path-break">{data.currentPath}</span>
                </div>
                {data.parentPath && (
                  <button
                    type="button"
                    className="btn btn-sm"
                    onClick={() => void loadPath(data.parentPath!)}
                  >
                    <ArrowUp size={13} /> Вверх
                  </button>
                )}
              </div>
            </>
          )}

          {err && <div className="alert alert-danger">{err}</div>}

          <div
            style={{
              maxHeight: 250,
              overflowY: "auto",
              border: "1px solid var(--border-subtle)",
              borderRadius: 8,
              background: "var(--bg-input)"
            }}
          >
            {loading ? (
              <div style={{ padding: 14, color: "var(--text-secondary)" }}>Загрузка каталогов...</div>
            ) : !data || data.directories.length === 0 ? (
              <div style={{ padding: 14, color: "var(--text-muted)" }}>Вложенных папок нет. Можно выбрать этот каталог целиком.</div>
            ) : (
              data.directories.map((dir) => (
                <button
                  key={dir.fullPath}
                  type="button"
                  onClick={() => void loadPath(dir.fullPath)}
                  style={{
                    width: "100%",
                    display: "flex",
                    alignItems: "center",
                    gap: 10,
                    padding: "9px 12px",
                    border: "none",
                    borderBottom: "1px solid var(--border-subtle)",
                    background: "transparent",
                    color: "var(--text-primary)",
                    textAlign: "left",
                    cursor: "pointer",
                    fontSize: 13.5
                  }}
                >
                  <Folder size={15} style={{ color: "var(--accent)", flexShrink: 0 }} />
                  <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>{dir.name}</span>
                </button>
              ))
            )}
          </div>
        </div>

        <div className="modal-foot">
          <button type="button" className="btn" onClick={onClose}>
            Отмена
          </button>
          <button
            type="button"
            className="btn btn-primary"
            disabled={!data}
            onClick={() => {
              if (data) {
                onSelect(data.currentPath);
                onClose();
              }
            }}
          >
            Выбрать этот путь
          </button>
        </div>
      </div>
    </div>
  );
}

function UserConnectQrModal({
  username,
  notify,
  onClose
}: {
  username: string;
  notify: (msg: string) => void;
  onClose: () => void;
}) {
  const [profile, setProfile] = useState<DeviceProfileDto | null>(null);
  const [err, setErr] = useState<string | null>(null);

  useEffect(() => {
    api
      .deviceProfile(username)
      .then(setProfile)
      .catch((e) => setErr(e instanceof Error ? e.message : "Не удалось загрузить профиль"));
  }, [username]);

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const copyUrl = async () => {
    if (!profile) return;
    await navigator.clipboard.writeText(profile.connectUrl);
    notify("Ссылка подключения скопирована");
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-box" style={{ width: "min(94vw, 440px)" }} role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
        <div className="modal-head">
          <h3 style={{ margin: 0, fontSize: 16 }}>Подключение: {username}</h3>
          <button className="btn btn-icon btn-sm" onClick={onClose} aria-label="Закрыть">
            <X size={15} />
          </button>
        </div>
        <div className="modal-body" style={{ display: "flex", flexDirection: "column", alignItems: "center", gap: 14 }}>
          {err ? (
            <div className="alert alert-danger" style={{ width: "100%" }}>{err}</div>
          ) : !profile ? (
            <div style={{ padding: 20, color: "var(--text-secondary)" }}>Генерация QR-кода...</div>
          ) : (
            <>
              <div
                className="qr-frame"
                style={{ width: 224, height: 224, flexShrink: 0 }}
                dangerouslySetInnerHTML={{ __html: profile.qrSvg }}
              />
              <p style={{ margin: 0, fontSize: 12.5, color: "var(--text-secondary)", textAlign: "center" }}>
                Отсканируйте QR-код в Android-приложении или скопируйте ссылку для Windows-клиента. Пароль вводится отдельно.
              </p>
              <div style={{ width: "100%", display: "flex", flexDirection: "column", gap: 6, fontSize: 12.5 }}>
                <div className="kv-row">
                  <span className="kv-label">SFTP</span>
                  <span className="mono">{profile.sftpHost}:{profile.sftpPort}</span>
                </div>
                {profile.lanHost && (
                  <div className="kv-row">
                    <span className="kv-label">LAN</span>
                    <span className="mono">{profile.lanHost}:{profile.sftpPort}</span>
                  </div>
                )}
              </div>
            </>
          )}
        </div>
        <div className="modal-foot">
          <button className="btn" onClick={onClose}>Закрыть</button>
          {profile && (
            <button className="btn btn-primary" onClick={() => void copyUrl()}>
              <Copy size={14} /> Копировать ссылку
            </button>
          )}
        </div>
      </div>
    </div>
  );
}

function VirtualFoldersEditor({
  folders,
  drives,
  onChange,
  onBrowse
}: {
  folders: VirtualFolderDto[];
  drives: ServerDriveDto[];
  onChange: (next: VirtualFolderDto[]) => void;
  onBrowse: (index: number) => void;
}) {
  const addDriveMount = (d: ServerDriveDto) => {
    const letter = d.root.replace(/[:\\/]+/g, "").toUpperCase() || "Disk";
    const baseName = `/Диск ${letter}`;
    let vpath = baseName;
    let i = 2;
    while (folders.some((f) => f.virtualPath.toLowerCase() === vpath.toLowerCase())) {
      vpath = `${baseName} (${i++})`;
    }
    onChange([...folders, { virtualPath: vpath, mappedPath: d.root }]);
  };

  const addEmpty = () => {
    const base = "/Раздел";
    let vpath = base;
    let i = 2;
    while (folders.some((f) => f.virtualPath.toLowerCase() === vpath.toLowerCase())) {
      vpath = `${base} ${i++}`;
    }
    onChange([...folders, { virtualPath: vpath, mappedPath: "" }]);
  };

  return (
    <div style={{ display: "flex", flexDirection: "column", gap: 8 }}>
      <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 8, flexWrap: "wrap" }}>
        <span className="field-label" style={{ margin: 0 }}>Дополнительные диски и разделы</span>
        <div style={{ display: "flex", gap: 6, flexWrap: "wrap" }}>
          {drives.map((d) => (
            <button
              key={d.root}
              type="button"
              className="btn btn-sm"
              onClick={() => addDriveMount(d)}
              title={`Добавить ${d.root} (${formatBytes(d.freeBytes)} своб.)`}
            >
              <HardDrive size={12} /> + {d.root.replace(/\\+$/, "")}
            </button>
          ))}
          <button type="button" className="btn btn-sm" onClick={addEmpty}>
            <Plus size={12} /> Раздел
          </button>
        </div>
      </div>

      {folders.length === 0 ? (
        <div style={{ fontSize: 12, color: "var(--text-muted)", padding: "6px 0" }}>
          Дополнительные разделы не подключены (доступна только основная папка /).
        </div>
      ) : (
        <div className="tree-branches">
          <div className="tree-branch-scroll">
            {folders.map((vf, idx) => (
              <div key={idx} style={{ display: "flex", gap: 6, alignItems: "center" }}>
                <input
                  className="input mono"
                  style={{ width: 145, flexShrink: 0 }}
                  value={vf.virtualPath}
                  onChange={(e) => {
                    const next = [...folders];
                    next[idx] = { ...vf, virtualPath: e.target.value };
                    onChange(next);
                  }}
                  placeholder="/Диск G"
                  title="Имя раздела в облаке (например /Диск G)"
                />
                <input
                  className="input mono"
                  style={{ flex: 1, minWidth: 0 }}
                  value={vf.mappedPath}
                  onChange={(e) => {
                    const next = [...folders];
                    next[idx] = { ...vf, mappedPath: e.target.value };
                    onChange(next);
                  }}
                  placeholder="G:\"
                  title={vf.mappedPath || "Путь на сервере"}
                />
                <button type="button" className="btn btn-icon btn-sm" onClick={() => onBrowse(idx)} title="Выбрать папку/диск">
                  <FolderOpen size={13} />
                </button>
                <button
                  type="button"
                  className="btn btn-icon btn-sm btn-danger"
                  onClick={() => onChange(folders.filter((_, i) => i !== idx))}
                  title="Удалить раздел"
                >
                  <Trash2 size={13} />
                </button>
              </div>
            ))}
          </div>
        </div>
      )}
    </div>
  );
}

export function AdminUsersView({
  currentUsername,
  notify
}: {
  currentUsername: string;
  notify: (msg: string) => void;
}) {
  const [users, setUsers] = useState<AdminUserDto[]>([]);
  const [drives, setDrives] = useState<ServerDriveDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [qrUser, setQrUser] = useState<string | null>(null);
  const [editing, setEditing] = useState<{
    mode: "create" | "edit";
    originalUsername: string;
    username: string;
    password: string;
    homeDir: string;
    virtualFolders: VirtualFolderDto[];
    quotaGb: string;
    permissionPreset: "full" | "readwrite" | "readonly";
    status: number;
    isPortalAdmin: boolean;
    description: string;
    vaultMasterPassword: string;
    hasVault: boolean;
    hasRecoveryKey: boolean;
    vaultRevision: number;
  } | null>(null);

  const [browseTarget, setBrowseTarget] = useState<{ kind: "home" } | { kind: "vf"; index: number } | null>(null);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      const [res, browse] = await Promise.all([
        api.adminListUsers(),
        api.adminBrowseStorage().catch(() => null)
      ]);
      setUsers(res.users);
      if (browse) setDrives(browse.drives);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить пользователей.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  useEffect(() => {
    if (!editing) return;
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") setEditing(null);
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [editing]);

  const openCreate = () => {
    setEditing({
      mode: "create",
      originalUsername: "",
      username: "",
      password: "",
      homeDir: "",
      virtualFolders: [],
      quotaGb: "0",
      permissionPreset: "full",
      status: 1,
      isPortalAdmin: false,
      description: "",
      vaultMasterPassword: "",
      hasVault: false,
      hasRecoveryKey: false,
      vaultRevision: 0
    });
  };

  const openEdit = (u: AdminUserDto) => {
    setEditing({
      mode: "edit",
      originalUsername: u.username,
      username: u.username,
      password: "",
      homeDir: u.homeDir,
      virtualFolders: (u.virtualFolders ?? []).map((v) => ({ ...v })),
      quotaGb: String(Math.round(u.quotaGb)),
      permissionPreset: u.permissionPreset,
      status: u.status,
      isPortalAdmin: u.isPortalAdmin,
      description: u.description ?? "",
      vaultMasterPassword: "",
      hasVault: Boolean(u.hasVault),
      hasRecoveryKey: Boolean(u.hasRecoveryKey),
      vaultRevision: u.vaultRevision ?? 0
    });
  };

  const save = async () => {
    if (!editing) return;
    const cleanVfs = editing.virtualFolders.filter((v) => v.virtualPath.trim() && v.mappedPath.trim());
    try {
      if (editing.mode === "create") {
        await api.adminCreateUser({
          username: editing.username,
          password: editing.password,
          homeDir: editing.homeDir || undefined,
          quotaGb: Number(editing.quotaGb) || 0,
          permissionPreset: editing.permissionPreset,
          isPortalAdmin: editing.isPortalAdmin,
          description: editing.description || undefined,
          virtualFolders: cleanVfs,
          vaultMasterPassword: editing.vaultMasterPassword.trim() || undefined
        });
        notify(`Пользователь «${editing.username}» создан`);
      } else {
        await api.adminUpdateUser(editing.originalUsername, {
          newUsername: editing.username.trim() !== editing.originalUsername ? editing.username.trim() : undefined,
          status: editing.status,
          password: editing.password || undefined,
          homeDir: editing.homeDir || undefined,
          quotaGb: Number(editing.quotaGb) || 0,
          permissionPreset: editing.permissionPreset,
          isPortalAdmin: editing.isPortalAdmin,
          description: editing.description || undefined,
          virtualFolders: cleanVfs,
          vaultMasterPassword: editing.vaultMasterPassword.trim() || undefined
        });
        notify(`Профиль «${editing.username.trim()}» обновлён`);
      }
      setEditing(null);
      await load();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось сохранить пользователя");
    }
  };

  const toggleStatus = async (u: AdminUserDto) => {
    if (u.username.toLowerCase() === currentUsername.toLowerCase()) {
      notify("Нельзя отключить текущего пользователя.");
      return;
    }
    try {
      const nextStatus = u.status === 1 ? 0 : 1;
      await api.adminUpdateUser(u.username, {
        status: nextStatus,
        homeDir: u.homeDir,
        quotaGb: Math.round(u.quotaGb),
        permissionPreset: u.permissionPreset,
        isPortalAdmin: u.isPortalAdmin,
        description: u.description ?? undefined
      });
      notify(nextStatus === 1 ? `Пользователь «${u.username}» включён` : `Пользователь «${u.username}» отключён`);
      await load();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось изменить статус");
    }
  };

  const remove = async (username: string) => {
    if (!window.confirm(`Удалить учётную запись «${username}»? Файлы на диске не удаляются.`)) return;
    try {
      await api.adminDeleteUser(username);
      notify(`Пользователь «${username}» удалён`);
      await load();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось удалить пользователя");
    }
  };

  const presetLabel = (p: string) =>
    p === "full" ? "Полный доступ" : p === "readwrite" ? "Чтение и запись" : "Только чтение";

  return (
    <div className="content-inner">
      <div className="surface surface-pad">
        <div className="section-head">
          <div>
            <h2 className="section-title">Пользователи и права доступа</h2>
            <p className="section-sub">
              Учётные записи едины для веб-портала, Windows (SFTP) и Android (SFTP/WebDAV).
            </p>
          </div>
          <div className="toolbar-group">
            <button className="btn" onClick={() => void load()} disabled={loading}>
              <RefreshCw size={15} /> Обновить
            </button>
            <button className="btn btn-primary" onClick={openCreate}>
              <UserPlus size={15} /> Добавить пользователя
            </button>
          </div>
        </div>
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      <div className="surface">
        {loading ? (
          <div className="empty-state">
            <p>Загрузка пользователей...</p>
          </div>
        ) : (
          <div className="file-table-wrap">
            <table className="file-table responsive-cards">
              <thead>
                <tr>
                  <th>Пользователь</th>
                  <th className="hide-md">Домашняя папка</th>
                  <th className="nowrap">Права</th>
                  <th className="nowrap">Квота</th>
                  <th className="nowrap">Статус</th>
                  <th style={{ textAlign: "right" }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {users.map((u) => (
                  <tr key={u.username}>
                    <td data-label="Пользователь">
                      <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                        <span className="path-break" style={{ fontWeight: 600 }}>{u.username}</span>
                        {u.isPortalAdmin && <span className="pill pill-accent">Админ</span>}
                      </div>
                      {u.description && (
                        <div style={{ fontSize: 12, color: "var(--text-secondary)", marginTop: 2 }}>{u.description}</div>
                      )}
                    </td>
                    <td data-label="Домашняя папка" className="hide-md mono path-break" style={{ fontSize: 12 }}>
                      <div>{u.homeDir}</div>
                      {u.virtualFolders && u.virtualFolders.length > 0 && (
                        <div style={{ fontSize: 11, color: "var(--accent)", marginTop: 3 }}>
                          +{u.virtualFolders.length} разд.: {u.virtualFolders.map((v) => `${v.virtualPath} (${v.mappedPath})`).join(", ")}
                        </div>
                      )}
                    </td>
                    <td data-label="Права" className="nowrap">{presetLabel(u.permissionPreset)}</td>
                    <td data-label="Квота" className="tabular nowrap">
                      {u.quotaSize > 0
                        ? `${formatBytes(u.usedQuotaSize)} / ${u.quotaGb} ГБ`
                        : `${formatBytes(u.usedQuotaSize)} / Без лимита`}
                    </td>
                    <td data-label="Статус">
                      <span className={`pill ${u.status === 1 ? "pill-success" : "pill-danger"}`}>
                        {u.status === 1 ? "Активен" : "Отключён"}
                      </span>
                    </td>
                    <td>
                      <div className="row-actions">
                        <button className="btn btn-icon btn-sm" onClick={() => setQrUser(u.username)} title="Подключить устройство (QR)" aria-label={`QR ${u.username}`}>
                          <QrCode size={14} />
                        </button>
                        <button className="btn btn-icon btn-sm" onClick={() => openEdit(u)} title="Редактировать" aria-label={`Редактировать ${u.username}`}>
                          <Pencil size={14} />
                        </button>
                        {(() => {
                          const isSelf = u.username.toLowerCase() === currentUsername.toLowerCase();
                          return (
                            <>
                              <button
                                className="btn btn-icon btn-sm"
                                disabled={isSelf}
                                onClick={() => void toggleStatus(u)}
                                title={isSelf ? "Нельзя отключить текущего пользователя" : (u.status === 1 ? "Отключить" : "Включить")}
                                aria-label={`Переключить статус ${u.username}`}
                              >
                                <Power size={14} />
                              </button>
                              <button
                                className="btn btn-icon btn-sm btn-danger"
                                disabled={isSelf}
                                onClick={() => void remove(u.username)}
                                title={isSelf ? "Нельзя удалить текущего пользователя" : "Удалить"}
                                aria-label={`Удалить ${u.username}`}
                              >
                                <Trash2 size={14} />
                              </button>
                            </>
                          );
                        })()}
                      </div>
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {editing && (
        <div className="modal-backdrop" onClick={() => setEditing(null)}>
          <div className="modal-box" role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h3>{editing.mode === "create" ? "Новый пользователь" : `Редактирование: ${editing.username}`}</h3>
              <button className="btn btn-icon btn-sm" onClick={() => setEditing(null)} aria-label="Закрыть">
                <X size={16} />
              </button>
            </div>

            <div className="modal-body">
              <div className="field-group">
                <label className="field-label">Логин</label>
                <input
                  className="input"
                  autoFocus={editing.mode === "create"}
                  value={editing.username}
                  onChange={(e) => setEditing({ ...editing, username: e.target.value })}
                  placeholder="Например: family"
                />
              </div>

              <div className="field-group">
                <label className="field-label">
                  {editing.mode === "create" ? "Пароль" : "Новый пароль (оставьте пустым, чтобы не менять)"}
                </label>
                <input
                  className="input"
                  type="password"
                  value={editing.password}
                  onChange={(e) => setEditing({ ...editing, password: e.target.value })}
                />
              </div>

              <div className="field-group">
                <label className="field-label">Домашняя папка на сервере (пусто = подпапка по логину)</label>
                <div style={{ display: "flex", gap: 8 }}>
                  <input
                    className="input mono"
                    style={{ flex: 1, minWidth: 0 }}
                    value={editing.homeDir}
                    onChange={(e) => setEditing({ ...editing, homeDir: e.target.value })}
                    placeholder="По умолчанию — подпапка"
                  />
                  <button
                    type="button"
                    className="btn"
                    onClick={() => setBrowseTarget({ kind: "home" })}
                    style={{ flexShrink: 0 }}
                  >
                    <FolderOpen size={14} /> Обзор
                  </button>
                </div>
              </div>

              <VirtualFoldersEditor
                folders={editing.virtualFolders}
                drives={drives}
                onChange={(next) => setEditing({ ...editing, virtualFolders: next })}
                onBrowse={(index) => setBrowseTarget({ kind: "vf", index })}
              />

              <div className="form-grid-2">
                <div className="field-group">
                  <label className="field-label">Права на файлы</label>
                  <select
                    className="select"
                    value={editing.permissionPreset}
                    onChange={(e) =>
                      setEditing({
                        ...editing,
                        permissionPreset: e.target.value as "full" | "readwrite" | "readonly"
                      })
                    }
                  >
                    <option value="full">Полный доступ</option>
                    <option value="readwrite">Чтение и запись</option>
                    <option value="readonly">Только чтение</option>
                  </select>
                </div>

                <div className="field-group">
                  <label className="field-label">Квота, ГБ (0 = без лимита)</label>
                  <input
                    className="input tabular"
                    type="number"
                    min={0}
                    value={editing.quotaGb}
                    onChange={(e) => setEditing({ ...editing, quotaGb: e.target.value })}
                  />
                </div>
              </div>

              {editing.mode === "edit" && (
                <div className="field-group">
                  <label className="field-label">Состояние учётной записи</label>
                  <select
                    className="select"
                    value={editing.status}
                    onChange={(e) => setEditing({ ...editing, status: Number(e.target.value) })}
                  >
                    <option value={1}>Активен</option>
                    <option value={0}>Отключён</option>
                  </select>
                </div>
              )}

              <div className="field-group">
                <label className="field-label">Заметка</label>
                <input
                  className="input"
                  value={editing.description}
                  onChange={(e) => setEditing({ ...editing, description: e.target.value })}
                  placeholder="Например: Ноутбук и телефон"
                />
              </div>

              <div
                className="field-group"
                style={{
                  borderTop: "1px solid var(--border-subtle)",
                  paddingTop: 12,
                  marginTop: 4
                }}
              >
                <div style={{ display: "flex", alignItems: "center", justifyContent: "space-between", gap: 8, marginBottom: 6 }}>
                  <label className="field-label" style={{ margin: 0 }}>
                    {editing.mode === "create"
                      ? "Мастер-пароль сейфа (необязательно)"
                      : "Мастер-пароль сейфа паролей (оставьте пустым, чтобы не менять)"}
                  </label>
                  {editing.mode === "edit" && editing.hasVault && (
                    <button
                      type="button"
                      className="btn btn-sm btn-danger"
                      onClick={async () => {
                        if (!window.confirm(`Сбросить сейф паролей для «${editing.originalUsername}»?`)) return;
                        try {
                          await api.adminResetUserVault(editing.originalUsername);
                          setEditing({ ...editing, hasVault: false, hasRecoveryKey: false, vaultRevision: 0 });
                          notify("Сейф пользователя сброшен.");
                          await load();
                        } catch (e) {
                          notify(e instanceof Error ? e.message : "Не удалось сбросить сейф");
                        }
                      }}
                    >
                      Сбросить сейф
                    </button>
                  )}
                </div>
                {editing.mode === "edit" && (
                  <div style={{ fontSize: 12, color: "var(--text-secondary)", marginBottom: 6 }}>
                    {!editing.hasVault
                      ? "Сейф ещё не создан — задайте мастер-пароль или пользователь создаст его сам."
                      : editing.hasRecoveryKey
                      ? `Сейф активен (#${editing.vaultRevision}). Смена перешифрует его без потери паролей.`
                      : `Сейф создан (#${editing.vaultRevision}), но ключ восстановления ещё не сохранён — пользователь должен один раз открыть «Пароли» или можно сбросить сейф.`}
                  </div>
                )}
                <input
                  className="input"
                  type="password"
                  value={editing.vaultMasterPassword}
                  onChange={(e) => setEditing({ ...editing, vaultMasterPassword: e.target.value })}
                  placeholder={editing.mode === "edit" ? "Новый мастер-пароль сейфа" : "Задать мастер-пароль сразу"}
                />
              </div>

              <label style={{ display: "flex", alignItems: "center", gap: 8, cursor: "pointer" }}>
                <input
                  type="checkbox"
                  checked={editing.isPortalAdmin}
                  onChange={(e) => setEditing({ ...editing, isPortalAdmin: e.target.checked })}
                />
                Права администратора портала AuraCloud
              </label>
            </div>

            <div className="modal-foot">
              <button className="btn" onClick={() => setEditing(null)}>
                Отмена
              </button>
              <button className="btn btn-primary" onClick={() => void save()}>
                Сохранить
              </button>
            </div>
          </div>
        </div>
      )}

      {browseTarget && editing && (
        <ServerFolderPickerModal
          initialPath={
            browseTarget.kind === "home"
              ? editing.homeDir || undefined
              : editing.virtualFolders[browseTarget.index]?.mappedPath || undefined
          }
          onSelect={(p) => {
            if (browseTarget.kind === "home") {
              setEditing({ ...editing, homeDir: p });
            } else {
              const next = [...editing.virtualFolders];
              const item = next[browseTarget.index];
              if (item) next[browseTarget.index] = { ...item, mappedPath: p };
              setEditing({ ...editing, virtualFolders: next });
            }
          }}
          onClose={() => setBrowseTarget(null)}
        />
      )}

      {qrUser && (
        <UserConnectQrModal
          username={qrUser}
          notify={notify}
          onClose={() => setQrUser(null)}
        />
      )}
    </div>
  );
}

export function AdminActivityView({ notify }: { notify: (msg: string) => void }) {
  const [data, setData] = useState<AdminActivityDto | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      setData(await api.adminActivity());
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить активность.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const unban = async (ip: string) => {
    try {
      await api.adminUnbanIp(ip);
      notify(`IP ${ip} разблокирован`);
      await load();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось снять блокировку");
    }
  };

  return (
    <div className="content-inner">
      <div className="surface surface-pad">
        <div className="section-head">
          <div>
            <h2 className="section-title">Активность и защита от подбора пароля</h2>
            <p className="section-sub">Текущие сеансы SFTP/WebDAV и заблокированные адреса Defender.</p>
          </div>
          <button className="btn" onClick={() => void load()} disabled={loading}>
            <RefreshCw size={15} /> Обновить
          </button>
        </div>
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      {data && (
        <>
          <div className="surface surface-pad">
            <h3 className="section-title" style={{ marginBottom: 12 }}>
              Активные подключения ({data.connections?.length ?? 0})
            </h3>
            {!data.connections || data.connections.length === 0 ? (
              <div style={{ color: "var(--text-secondary)" }}>Активных потоков сейчас нет.</div>
            ) : (
              <div className="file-table-wrap">
                <table className="file-table responsive-cards">
                  <thead>
                    <tr>
                      <th>Пользователь</th>
                      <th className="nowrap">Протокол</th>
                      <th className="nowrap">IP-адрес</th>
                      <th className="nowrap">Длительность</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.connections.map((c, idx) => {
                      let dur = "—";
                      if (c.connection_time && c.connection_time > 0) {
                        const sec = Math.max(0, Math.floor((Date.now() - c.connection_time) / 1000));
                        const h = String(Math.floor(sec / 3600)).padStart(2, "0");
                        const m = String(Math.floor((sec % 3600) / 60)).padStart(2, "0");
                        const s = String(sec % 60).padStart(2, "0");
                        dur = `${h}:${m}:${s}`;
                      }
                      return (
                        <tr key={c.id ?? idx}>
                          <td data-label="Пользователь" className="path-break" style={{ fontWeight: 500 }}>{c.username || "—"}</td>
                          <td data-label="Протокол" className="nowrap">{c.protocol || "—"}</td>
                          <td data-label="IP-адрес" className="mono tabular nowrap">{c.remote_addr || "—"}</td>
                          <td data-label="Длительность" className="tabular nowrap" style={{ color: "var(--text-secondary)" }}>{dur}</td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            )}
          </div>

          <div className="surface surface-pad">
            <h3 className="section-title" style={{ marginBottom: 4 }}>
              Блокировки IP (Defender: {data.defender?.length ?? 0})
            </h3>
            <p className="section-sub" style={{ marginBottom: 12 }}>
              Defender автоматически временно блокирует IP после нескольких неверных попыток входа.
            </p>
            {!data.defender || data.defender.length === 0 ? (
              <div style={{ display: "inline-flex", alignItems: "center", gap: 8, color: "var(--success)" }}>
                <ShieldCheck size={16} /> Заблокированных IP-адресов нет.
              </div>
            ) : (
              <div className="file-table-wrap">
                <table className="file-table responsive-cards">
                  <thead>
                    <tr>
                      <th>IP-адрес</th>
                      <th className="nowrap">Счётчик нарушений</th>
                      <th style={{ textAlign: "right" }}>Действие</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.defender.map((d, idx) => {
                      const ip = d.ip || d.id || "";
                      return (
                        <tr key={ip || idx}>
                          <td data-label="IP-адрес" className="mono tabular nowrap">{ip}</td>
                          <td data-label="Нарушений" className="tabular nowrap">{d.score ?? "—"}</td>
                          <td style={{ textAlign: "right" }}>
                            <button className="btn btn-sm" onClick={() => void unban(d.id || ip)}>
                              <ShieldAlert size={14} /> Разблокировать
                            </button>
                          </td>
                        </tr>
                      );
                    })}
                  </tbody>
                </table>
              </div>
            )}
          </div>
        </>
      )}
    </div>
  );
}

export function AdminSystemView({
  notify,
  onStorageChanged
}: {
  currentUsername: string;
  notify: (msg: string) => void;
  onStorageChanged?: () => void;
}) {
  const [activity, setActivity] = useState<AdminActivityDto | null>(null);
  const [users, setUsers] = useState<AdminUserDto[]>([]);
  const [drives, setDrives] = useState<ServerBrowseDto["drives"]>([]);
  const [defaultRoot, setDefaultRoot] = useState("");
  const [savedDefaultRoot, setSavedDefaultRoot] = useState("");
  const [draftFolders, setDraftFolders] = useState<Record<string, string>>({});
  const [draftVfs, setDraftVfs] = useState<Record<string, VirtualFolderDto[]>>({});
  const [editingUserVfs, setEditingUserVfs] = useState<string | null>(null);
  const [loadingFolders, setLoadingFolders] = useState(true);
  const [savingFolders, setSavingFolders] = useState(false);

  const [pickerTarget, setPickerTarget] = useState<{ kind: "root" } | { kind: "user"; username: string } | { kind: "vf"; username: string; index: number } | null>(null);

  const [updateInfo, setUpdateInfo] = useState<UpdateCheckResult | null>(null);
  const [checking, setChecking] = useState(false);
  const [applying, setApplying] = useState(false);

  const loadAll = async () => {
    setLoadingFolders(true);
    try {
      const [actRes, usersRes, browseRes] = await Promise.all([
        api.adminActivity(),
        api.adminListUsers(),
        api.adminBrowseStorage().catch(() => null)
      ]);
      setActivity(actRes);
      setDefaultRoot(actRes.storageRoot);
      setSavedDefaultRoot(actRes.storageRoot);
      setUsers(usersRes.users);
      const map: Record<string, string> = {};
      const vfMap: Record<string, VirtualFolderDto[]> = {};
      for (const u of usersRes.users) {
        map[u.username] = u.homeDir;
        vfMap[u.username] = (u.virtualFolders ?? []).map((v) => ({ ...v }));
      }
      setDraftFolders(map);
      setDraftVfs(vfMap);
      if (browseRes) {
        setDrives(browseRes.drives);
      }
    } catch {
      // Errors are shown via empty/status states
    } finally {
      setLoadingFolders(false);
    }
  };

  useEffect(() => {
    void loadAll();
  }, []);

  const serializeVfs = (list?: VirtualFolderDto[]) =>
    (list ?? [])
      .filter((v) => v.virtualPath.trim() && v.mappedPath.trim())
      .map((v) => `${v.virtualPath.trim().replace(/^\/+|\/+$/g, "").toLowerCase()}=${v.mappedPath.trim().replace(/[\\/]+$/, "").toLowerCase()}`)
      .sort()
      .join("|");

  const hasDirtyFolders =
    defaultRoot.trim() !== savedDefaultRoot.trim() ||
    users.some(
      (u) =>
        (draftFolders[u.username] ?? "").trim() !== (u.homeDir ?? "").trim() ||
        serializeVfs(draftVfs[u.username]) !== serializeVfs(u.virtualFolders)
    );

  const joinWinPath = (base: string, child: string) => {
    const clean = base.trim().replace(/[\\/]+$/, "");
    return clean ? `${clean}\\${child}` : child;
  };

  const applySubfoldersForAllDraft = () => {
    const base = defaultRoot.trim() || savedDefaultRoot.trim();
    if (!base) return;
    const next: Record<string, string> = { ...draftFolders };
    for (const u of users) {
      next[u.username] = joinWinPath(base, u.username);
    }
    setDraftFolders(next);
  };

  const applySingleRootForAllDraft = () => {
    const base = defaultRoot.trim() || savedDefaultRoot.trim();
    if (!base) return;
    const next: Record<string, string> = { ...draftFolders };
    for (const u of users) {
      next[u.username] = base;
    }
    setDraftFolders(next);
  };

  const saveUserFolders = async () => {
    setSavingFolders(true);
    try {
      const assignments = users.map((u) => ({
        username: u.username,
        homeDir: (draftFolders[u.username] ?? u.homeDir ?? "").trim(),
        virtualFolders: (draftVfs[u.username] ?? []).filter((v) => v.virtualPath.trim() && v.mappedPath.trim())
      }));
      const res = await api.adminUpdateUserFolders({
        assignments,
        defaultStorageRoot: defaultRoot.trim() || undefined
      });
      notify(
        res.updatedUsers > 0
          ? `Папки и разделы обновлены (пользователей: ${res.updatedUsers})`
          : `Настройки хранилища сохранены: ${res.storageRoot}`
      );
      await loadAll();
      onStorageChanged?.();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось сохранить папки пользователей");
    } finally {
      setSavingFolders(false);
    }
  };

  const checkUpdates = async () => {
    setChecking(true);
    try {
      const res = await api.adminCheckUpdates();
      setUpdateInfo(res);
      if (res.error) notify(res.error);
      else if (res.updateAvailable) notify(`Доступна новая версия ${res.latestVersion}`);
      else notify("Установлена актуальная версия сервера");
    } catch (e) {
      notify(e instanceof Error ? e.message : "Ошибка проверки обновлений");
    } finally {
      setChecking(false);
    }
  };

  const applyUpdate = async () => {
    if (!window.confirm("Установить обновление сервера сейчас? Портал перезапустится на 5–10 секунд.")) return;
    setApplying(true);
    try {
      const res = await api.adminApplyUpdates();
      notify(res.message);
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось запустить обновление");
      setApplying(false);
    }
  };

  const presetLabel = (p: string) =>
    p === "full" ? "Полный доступ" : p === "readwrite" ? "Чтение и запись" : "Только чтение";

  return (
    <div className="content-inner">
      {activity && (
        <div className="stats-row">
          <div className="stat-tile">
            <span className="stat-label">Ядро хранения (SFTPGo)</span>
            <span className="stat-value" style={{ fontSize: 16 }}>
              <span className={`pill ${activity.sftpGoHealthy ? "pill-success" : "pill-danger"}`}>
                {activity.sftpGoHealthy ? "Работает" : "Не отвечает"}
              </span>
            </span>
          </div>

          <div className="stat-tile">
            <span className="stat-label">
              {activity.disks && activity.disks.length > 1
                ? `Свободно на дисках (${activity.disks.length})`
                : "Свободно на сервере"}
            </span>
            <span className="stat-value tabular">
              {activity.diskTotalBytes > 0
                ? `${formatBytes(activity.diskFreeBytes)} из ${formatBytes(activity.diskTotalBytes)}`
                : "—"}
            </span>
            {activity.diskTotalBytes > 0 && (
              <div className="progress-track" style={{ marginTop: 8 }}>
                <div
                  className="progress-fill"
                  style={{
                    width: `${Math.min(100, Math.round(((activity.diskTotalBytes - activity.diskFreeBytes) / activity.diskTotalBytes) * 100))}%`
                  }}
                />
              </div>
            )}
            {activity.disks && activity.disks.length > 1 && (
              <div style={{ display: "flex", flexDirection: "column", gap: 3, marginTop: 8 }}>
                {activity.disks.map((d) => (
                  <div key={d.root} style={{ display: "flex", justifyContent: "space-between", fontSize: 11.5, color: "var(--text-secondary)" }}>
                    <span>{d.label}</span>
                    <span className="tabular">{formatBytes(d.freeBytes)} / {formatBytes(d.totalBytes)}</span>
                  </div>
                ))}
              </div>
            )}
          </div>

          <div className="stat-tile">
            <span className="stat-label">Версия сервера</span>
            <span className="stat-value tabular">v{activity.serverVersion}</span>
          </div>
        </div>
      )}

      <div className="surface surface-pad">
        <div className="section-head">
          <div>
            <h2 className="section-title">Доступ пользователей к папкам и дискам</h2>
            <p className="section-sub">
              Назначьте каждому пользователю его домашнюю папку или общий диск сервера. Изменения сразу действуют в веб-портале, Windows и Android.
            </p>
          </div>
          <div className="toolbar-group">
            <button type="button" className="btn btn-sm" onClick={() => void loadAll()} disabled={loadingFolders}>
              <RefreshCw size={14} /> Обновить
            </button>
            <button
              type="button"
              className="btn btn-primary btn-sm"
              disabled={savingFolders || (!hasDirtyFolders && users.length > 0)}
              onClick={() => void saveUserFolders()}
            >
              {savingFolders ? "Сохранение..." : "Сохранить папки"}
            </button>
          </div>
        </div>

        <div style={{ display: "flex", flexDirection: "column", gap: 12, marginTop: 16 }}>
          {drives.length > 0 && (
            <div>
              <div className="field-label" style={{ marginBottom: 6 }}>Диски сервера (быстрая подстановка корня)</div>
              <div className="drive-chips">
                {drives.map((d) => {
                  const active = defaultRoot.toLowerCase().startsWith(d.root.toLowerCase());
                  return (
                    <button
                      key={d.root}
                      type="button"
                      className={`btn btn-sm ${active ? "btn-primary" : ""}`}
                      onClick={() => setDefaultRoot(d.root)}
                    >
                      <HardDrive size={13} /> {d.label} · {formatBytes(d.freeBytes)} своб.
                    </button>
                  );
                })}
              </div>
            </div>
          )}

          <div className="field-group">
            <label className="field-label">Корень хранилища по умолчанию (для новых пользователей и шаблонов)</label>
            <div style={{ display: "flex", gap: 8, flexWrap: "wrap" }}>
              <input
                className="input mono"
                style={{ flex: 1, minWidth: 220 }}
                value={defaultRoot}
                onChange={(e) => setDefaultRoot(e.target.value)}
                placeholder="Например: D:\Storage"
              />
              <button type="button" className="btn" onClick={() => setPickerTarget({ kind: "root" })}>
                <FolderOpen size={15} /> Выбрать…
              </button>
              <button type="button" className="btn" onClick={applySingleRootForAllDraft} title="Назначить этот путь напрямую всем пользователям">
                Всем одну папку
              </button>
              <button type="button" className="btn" onClick={applySubfoldersForAllDraft} title="Назначить каждому подпапку вида <корень>\<логин> (создастся автоматически)">
                Всем личные папки
              </button>
            </div>
          </div>
        </div>

        <div style={{ marginTop: 16, border: "1px solid var(--border-subtle)", borderRadius: 10, overflow: "hidden" }}>
          <div style={{ background: "var(--bg-surface-elevated)", padding: "10px 16px", borderBottom: "1px solid var(--border-subtle)", fontSize: 12, fontWeight: 600, color: "var(--text-muted)" }}>
            Дерево доступа пользователей (основная папка / и подключённые разделы)
          </div>
          {loadingFolders ? (
            <div style={{ color: "var(--text-secondary)", padding: 16 }}>Загрузка списка пользователей...</div>
          ) : users.length === 0 ? (
            <div style={{ color: "var(--text-secondary)", padding: 16 }}>Пользователи не найдены.</div>
          ) : (
            <div>
              {users.map((u) => {
                const val = draftFolders[u.username] ?? u.homeDir ?? "";
                const vfs = draftVfs[u.username] ?? [];
                const dirty =
                  val.trim() !== (u.homeDir ?? "").trim() ||
                  serializeVfs(vfs) !== serializeVfs(u.virtualFolders);
                return (
                  <div key={u.username} className={`tree-card ${dirty ? "dirty" : ""}`}>
                    <div className="tree-head">
                      <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                        <span style={{ fontWeight: 600, fontSize: 14 }}>{u.username}</span>
                        {u.isPortalAdmin && <span className="pill pill-accent">Админ</span>}
                        <span style={{ fontSize: 12, color: "var(--text-secondary)" }}>
                          {presetLabel(u.permissionPreset)}
                          {u.description ? ` · ${u.description}` : ""}
                        </span>
                      </div>
                      <div className="toolbar-group" style={{ gap: 6 }}>
                        <button
                          type="button"
                          className="btn btn-sm"
                          title={`Назначить личную папку: ${joinWinPath(defaultRoot || savedDefaultRoot, u.username)} (создастся автоматически)`}
                          onClick={() =>
                            setDraftFolders((prev) => ({
                              ...prev,
                              [u.username]: joinWinPath(defaultRoot || savedDefaultRoot, u.username)
                            }))
                          }
                        >
                          Личная папка
                        </button>
                        <button
                          type="button"
                          className="btn btn-sm"
                          onClick={() => setEditingUserVfs(u.username)}
                        >
                          <HardDrive size={14} /> + Раздел{vfs.length > 0 ? ` (${vfs.length})` : ""}
                        </button>
                      </div>
                    </div>

                    <div className="tree-branches">
                      <div className="tree-branch-row">
                        <span className="tree-branch-label" title="Основная папка при открытии облака">
                          / (Основная)
                        </span>
                        <input
                          className="input mono"
                          style={{ height: 32, minWidth: 0 }}
                          value={val}
                          title={val}
                          onChange={(e) => setDraftFolders((prev) => ({ ...prev, [u.username]: e.target.value }))}
                          placeholder={joinWinPath(defaultRoot || "D:\\Storage", u.username)}
                        />
                        <button
                          type="button"
                          className="btn btn-sm"
                          onClick={() => setPickerTarget({ kind: "user", username: u.username })}
                        >
                          <FolderOpen size={13} /> Обзор…
                        </button>
                      </div>

                      {vfs.length > 0 && (
                        <div className="tree-branch-scroll">
                          {vfs.map((vf, idx) => (
                            <div key={`${vf.virtualPath}-${idx}`} className="tree-branch-row">
                              <span className="tree-branch-label mono" title={vf.virtualPath}>
                                {vf.virtualPath}
                              </span>
                              <input
                                className="input mono"
                                style={{ height: 30, minWidth: 0, fontSize: 12.5 }}
                                value={vf.mappedPath}
                                title={vf.mappedPath}
                                onChange={(e) =>
                                  setDraftVfs((prev) => {
                                    const next = [...(prev[u.username] ?? [])];
                                    if (next[idx]) next[idx] = { ...next[idx], mappedPath: e.target.value };
                                    return { ...prev, [u.username]: next };
                                  })
                                }
                              />
                              <div style={{ display: "flex", gap: 4 }}>
                                <button
                                  type="button"
                                  className="btn btn-icon btn-sm"
                                  title="Выбрать папку"
                                  onClick={() => setPickerTarget({ kind: "vf", username: u.username, index: idx })}
                                >
                                  <FolderOpen size={13} />
                                </button>
                                <button
                                  type="button"
                                  className="btn btn-icon btn-sm btn-danger"
                                  title="Отключить раздел"
                                  onClick={() =>
                                    setDraftVfs((prev) => ({
                                      ...prev,
                                      [u.username]: (prev[u.username] ?? []).filter((_, i) => i !== idx)
                                    }))
                                  }
                                >
                                  <Trash2 size={13} />
                                </button>
                              </div>
                            </div>
                          ))}
                        </div>
                      )}
                    </div>
                  </div>
                );
              })}
            </div>
          )}
        </div>
      </div>

      {editingUserVfs && (
        <div className="modal-backdrop" onClick={() => setEditingUserVfs(null)}>
          <div className="modal-box" style={{ width: "min(94vw, 560px)" }} role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h3 style={{ margin: 0, fontSize: 16 }}>Разделы и диски: {editingUserVfs}</h3>
              <button className="btn btn-icon btn-sm" onClick={() => setEditingUserVfs(null)} aria-label="Закрыть">
                <X size={15} />
              </button>
            </div>
            <div className="modal-body">
              <VirtualFoldersEditor
                folders={draftVfs[editingUserVfs] ?? []}
                drives={drives}
                onChange={(next) => setDraftVfs((prev) => ({ ...prev, [editingUserVfs]: next }))}
                onBrowse={(idx) => setPickerTarget({ kind: "vf", username: editingUserVfs, index: idx })}
              />
            </div>
            <div className="modal-foot">
              <button type="button" className="btn btn-primary" onClick={() => setEditingUserVfs(null)}>
                Готово
              </button>
            </div>
          </div>
        </div>
      )}

      {pickerTarget && (
        <ServerFolderPickerModal
          initialPath={
            pickerTarget.kind === "root"
              ? defaultRoot || activity?.storageRoot
              : pickerTarget.kind === "user"
              ? draftFolders[pickerTarget.username] || defaultRoot || activity?.storageRoot
              : draftVfs[pickerTarget.username]?.[pickerTarget.index]?.mappedPath || defaultRoot || activity?.storageRoot
          }
          onSelect={(p) => {
            if (pickerTarget.kind === "root") {
              setDefaultRoot(p);
            } else if (pickerTarget.kind === "user") {
              setDraftFolders((prev) => ({ ...prev, [pickerTarget.username]: p }));
            } else {
              const uname = pickerTarget.username;
              const idx = pickerTarget.index;
              setDraftVfs((prev) => {
                const list = [...(prev[uname] ?? [])];
                if (list[idx]) list[idx] = { ...list[idx], mappedPath: p };
                return { ...prev, [uname]: list };
              });
            }
          }}
          onClose={() => setPickerTarget(null)}
        />
      )}

      <div className="surface surface-pad">
        <div className="section-head">
          <div>
            <h2 className="section-title">Обновление сервера через GitHub Releases</h2>
            <p className="section-sub">
              Перед установкой проверяется цифровая подпись Ed25519 манифеста release.json и контрольная сумма SHA-256.
            </p>
          </div>
          <button
            className={`btn ${updateInfo?.updateAvailable && updateInfo.signatureVerified ? "" : "btn-primary"}`}
            onClick={() => void checkUpdates()}
            disabled={checking}
          >
            <RefreshCw size={15} /> {checking ? "Проверка..." : "Проверить обновления"}
          </button>
        </div>

        {updateInfo && (
          <div style={{ marginTop: 16, display: "flex", flexDirection: "column", gap: 12 }}>
            {updateInfo.error && <div className="alert alert-danger">{updateInfo.error}</div>}
            <div className="kv-row">
              <div className="kv-info">
                <span className="kv-label">Текущая / Последняя версия</span>
                <span className="kv-value tabular">
                  v{updateInfo.currentVersion} → {updateInfo.latestVersion ? `v${updateInfo.latestVersion}` : "неизвестно"}
                </span>
              </div>
              {updateInfo.signatureVerified && (
                <span className="pill pill-success">
                  <ShieldCheck size={14} /> Ed25519 подтверждена
                </span>
              )}
            </div>

            {updateInfo.notes && (
              <pre className="preview-text mono" style={{ maxHeight: 220 }}>
                {updateInfo.notes}
              </pre>
            )}

            {updateInfo.updateAvailable && updateInfo.signatureVerified && (
              <div>
                <button className="btn btn-primary" onClick={() => void applyUpdate()} disabled={applying}>
                  <DownloadCloud size={15} />
                  {applying ? "Обновление выполняется..." : `Установить v${updateInfo.latestVersion}`}
                </button>
              </div>
            )}
          </div>
        )}
      </div>
    </div>
  );
}
