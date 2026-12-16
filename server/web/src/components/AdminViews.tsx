import { useEffect, useState } from "react";
import {
  DownloadCloud,
  Pencil,
  RefreshCw,
  ShieldAlert,
  ShieldCheck,
  Trash2,
  UserPlus,
  X
} from "lucide-react";
import { api, formatBytes } from "../api";
import type { AdminActivityDto, AdminUserDto, UpdateCheckResult } from "../types";

export function AdminUsersView({
  currentUsername,
  notify
}: {
  currentUsername: string;
  notify: (msg: string) => void;
}) {
  const [users, setUsers] = useState<AdminUserDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [editing, setEditing] = useState<{
    mode: "create" | "edit";
    originalUsername: string;
    username: string;
    password: string;
    homeDir: string;
    quotaGb: string;
    permissionPreset: "full" | "readwrite" | "readonly";
    status: number;
    isPortalAdmin: boolean;
    description: string;
  } | null>(null);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      const res = await api.adminListUsers();
      setUsers(res.users);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить пользователей.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const openCreate = () => {
    setEditing({
      mode: "create",
      originalUsername: "",
      username: "",
      password: "",
      homeDir: "",
      quotaGb: "0",
      permissionPreset: "full",
      status: 1,
      isPortalAdmin: false,
      description: ""
    });
  };

  const openEdit = (u: AdminUserDto) => {
    setEditing({
      mode: "edit",
      originalUsername: u.username,
      username: u.username,
      password: "",
      homeDir: u.homeDir,
      quotaGb: String(Math.round(u.quotaGb)),
      permissionPreset: u.permissionPreset,
      status: u.status,
      isPortalAdmin: u.isPortalAdmin,
      description: u.description ?? ""
    });
  };

  const save = async () => {
    if (!editing) return;
    try {
      if (editing.mode === "create") {
        await api.adminCreateUser({
          username: editing.username,
          password: editing.password,
          homeDir: editing.homeDir || undefined,
          quotaGb: Number(editing.quotaGb) || 0,
          permissionPreset: editing.permissionPreset,
          isPortalAdmin: editing.isPortalAdmin,
          description: editing.description || undefined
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
          description: editing.description || undefined
        });
        notify(`Профиль «${editing.username.trim()}» обновлён`);
      }
      setEditing(null);
      await load();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось сохранить пользователя");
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
            <table className="file-table">
              <thead>
                <tr>
                  <th>Пользователь</th>
                  <th className="hide-sm">Домашняя папка</th>
                  <th>Права</th>
                  <th className="hide-sm">Квота</th>
                  <th>Статус</th>
                  <th style={{ textAlign: "right" }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {users.map((u) => (
                  <tr key={u.username}>
                    <td>
                      <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                        <span style={{ fontWeight: 600 }}>{u.username}</span>
                        {u.isPortalAdmin && <span className="pill pill-accent">Админ</span>}
                      </div>
                      {u.description && (
                        <div style={{ fontSize: 12, color: "var(--text-secondary)" }}>{u.description}</div>
                      )}
                    </td>
                    <td className="hide-sm mono" style={{ fontSize: 12 }}>
                      {u.homeDir}
                    </td>
                    <td>{presetLabel(u.permissionPreset)}</td>
                    <td className="hide-sm tabular">
                      {u.quotaSize > 0
                        ? `${formatBytes(u.usedQuotaSize)} / ${u.quotaGb} ГБ`
                        : `${formatBytes(u.usedQuotaSize)} / Без лимита`}
                    </td>
                    <td>
                      <span className={`pill ${u.status === 1 ? "pill-success" : "pill-danger"}`}>
                        {u.status === 1 ? "Активен" : "Отключён"}
                      </span>
                    </td>
                    <td>
                      <div className="row-actions">
                        <button className="btn btn-icon btn-sm" onClick={() => openEdit(u)} title="Редактировать">
                          <Pencil size={14} />
                        </button>
                        {u.username.toLowerCase() !== currentUsername.toLowerCase() && (
                          <button
                            className="btn btn-icon btn-sm btn-danger"
                            onClick={() => void remove(u.username)}
                            title="Удалить"
                          >
                            <Trash2 size={14} />
                          </button>
                        )}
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
          <div className="modal-box" onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h3>{editing.mode === "create" ? "Новый пользователь" : `Редактирование: ${editing.username}`}</h3>
              <button className="btn btn-icon btn-sm" onClick={() => setEditing(null)}>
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
                <input
                  className="input mono"
                  value={editing.homeDir}
                  onChange={(e) => setEditing({ ...editing, homeDir: e.target.value })}
                  placeholder="По умолчанию создастся подпапка пользователя"
                />
              </div>

              <div style={{ display: "grid", gridTemplateColumns: "1fr 1fr", gap: 12 }}>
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
                <table className="file-table">
                  <thead>
                    <tr>
                      <th>Пользователь</th>
                      <th>Протокол</th>
                      <th>Удалённый адрес</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.connections.map((c, idx) => (
                      <tr key={c.id ?? idx}>
                        <td style={{ fontWeight: 500 }}>{c.username || "—"}</td>
                        <td>{c.protocol || "—"}</td>
                        <td className="mono tabular">{c.remote_addr || "—"}</td>
                      </tr>
                    ))}
                  </tbody>
                </table>
              </div>
            )}
          </div>

          <div className="surface surface-pad">
            <h3 className="section-title" style={{ marginBottom: 12 }}>
              Блокировки Defender ({data.defender?.length ?? 0})
            </h3>
            {!data.defender || data.defender.length === 0 ? (
              <div style={{ display: "inline-flex", alignItems: "center", gap: 8, color: "var(--success)" }}>
                <ShieldCheck size={16} /> Заблокированных IP-адресов нет.
              </div>
            ) : (
              <div className="file-table-wrap">
                <table className="file-table">
                  <thead>
                    <tr>
                      <th>IP-адрес</th>
                      <th>Счётчик нарушений</th>
                      <th style={{ textAlign: "right" }}>Действие</th>
                    </tr>
                  </thead>
                  <tbody>
                    {data.defender.map((d, idx) => {
                      const ip = d.ip || d.id || "";
                      return (
                        <tr key={ip || idx}>
                          <td className="mono tabular">{ip}</td>
                          <td className="tabular">{d.score ?? "—"}</td>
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

export function AdminSystemView({ notify }: { notify: (msg: string) => void }) {
  const [activity, setActivity] = useState<AdminActivityDto | null>(null);
  const [updateInfo, setUpdateInfo] = useState<UpdateCheckResult | null>(null);
  const [checking, setChecking] = useState(false);
  const [applying, setApplying] = useState(false);

  useEffect(() => {
    api.adminActivity().then(setActivity).catch(() => {});
  }, []);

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
            <span className="stat-label">Свободно на сервере</span>
            <span className="stat-value tabular">
              {activity.diskTotalBytes > 0
                ? `${formatBytes(activity.diskFreeBytes)} из ${formatBytes(activity.diskTotalBytes)}`
                : "—"}
            </span>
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
            <h2 className="section-title">Обновление сервера через GitHub Releases</h2>
            <p className="section-sub">
              Перед установкой проверяется цифровая подпись Ed25519 манифеста release.json и контрольная сумма SHA-256.
            </p>
          </div>
          <button className="btn btn-primary" onClick={() => void checkUpdates()} disabled={checking}>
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
