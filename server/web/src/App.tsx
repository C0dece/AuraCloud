import { useCallback, useEffect, useState } from "react";
import {
  Activity,
  FolderOpen,
  KeyRound,
  Link2,
  LogOut,
  Menu,
  Moon,
  Server,
  Smartphone,
  Sun,
  Users,
  X
} from "lucide-react";
import { api, formatBytes, UnauthorizedError } from "./api";
import { AdminActivityView, AdminSystemView, AdminUsersView } from "./components/AdminViews";
import { ConnectView } from "./components/ConnectView";
import { FilesView } from "./components/FilesView";
import { PasswordsView } from "./components/PasswordsView";
import { PublicShareView } from "./components/PublicShareView";
import { SharesView } from "./components/SharesView";
import type { NavSection, StorageStats, ThemeMode, UserSessionInfo } from "./types";

const THEME_KEY = "auracloud_theme";

function applyTheme(mode: ThemeMode) {
  const effective =
    mode === "system"
      ? window.matchMedia("(prefers-color-scheme: light)").matches
        ? "light"
        : "dark"
      : mode;
  document.documentElement.setAttribute("data-theme", effective);
}

export function App() {
  const [theme, setTheme] = useState<ThemeMode>(() => {
    const saved = localStorage.getItem(THEME_KEY);
    return saved === "light" || saved === "dark" || saved === "system" ? saved : "dark";
  });

  const [authState, setAuthState] = useState<"loading" | "guest" | "auth">("loading");
  const [user, setUser] = useState<UserSessionInfo | null>(null);
  const [publicWebUrl, setPublicWebUrl] = useState<string>("");
  const [stats, setStats] = useState<StorageStats | null>(null);
  const [section, setSection] = useState<NavSection>("files");
  const [mobileMenu, setMobileMenu] = useState(false);

  const [loginUser, setLoginUser] = useState("");
  const [loginPass, setLoginPass] = useState("");
  const [loginError, setLoginError] = useState<string | null>(null);
  const [loginBusy, setLoginBusy] = useState(false);

  const [toasts, setToasts] = useState<Array<{ id: number; text: string }>>([]);

  useEffect(() => {
    applyTheme(theme);
    localStorage.setItem(THEME_KEY, theme);
  }, [theme]);

  const notify = useCallback((text: string) => {
    const id = Date.now() + Math.random();
    setToasts((prev) => [...prev.slice(-3), { id, text }]);
    setTimeout(() => {
      setToasts((prev) => prev.filter((t) => t.id !== id));
    }, 3600);
  }, []);

  const refreshStats = useCallback(() => {
    api
      .storageStats()
      .then(setStats)
      .catch(() => {});
  }, []);

  const bootstrap = useCallback(async () => {
    try {
      const me = await api.me();
      setUser(me.user);
      setPublicWebUrl(me.endpoints?.webUrl ?? "");
      setAuthState("auth");
      refreshStats();
    } catch (e) {
      if (e instanceof UnauthorizedError) {
        setAuthState("guest");
      } else {
        setAuthState("guest");
      }
    }
  }, [refreshStats]);

  const publicShareMatch = /^\/web\/shares\/([^/?#]+)/i.exec(window.location.pathname);

  useEffect(() => {
    if (publicShareMatch) return;
    void bootstrap();
  }, [bootstrap, Boolean(publicShareMatch)]);

  const handleLogin = async (ev: React.FormEvent) => {
    ev.preventDefault();
    setLoginBusy(true);
    setLoginError(null);
    try {
      const res = await api.login(loginUser.trim(), loginPass);
      setUser(res.user);
      setLoginPass("");
      setAuthState("auth");
      refreshStats();
    } catch (e) {
      setLoginError(e instanceof Error ? e.message : "Не удалось войти.");
    } finally {
      setLoginBusy(false);
    }
  };

  const handleLogout = async () => {
    await api.logout().catch(() => {});
    setUser(null);
    setStats(null);
    setAuthState("guest");
    setSection("files");
  };

  const toggleThemeQuick = () => {
    setTheme((prev) => (prev === "dark" ? "light" : "dark"));
  };

  const pageTitle: Record<NavSection, string> = {
    files: "Мои файлы",
    passwords: "Пароли",
    shares: "Общие ссылки",
    connect: "Подключить устройство",
    "admin-users": "Пользователи",
    "admin-activity": "Активность и защита",
    "admin-system": "Система и обновления"
  };

  if (publicShareMatch) {
    return (
      <PublicShareView
        shareId={decodeURIComponent(publicShareMatch[1])}
        theme={theme}
        onToggleTheme={toggleThemeQuick}
      />
    );
  }

  if (authState === "loading") {
    return (
      <div className="auth-shell">
        <div className="auth-card" style={{ textAlign: "center" }}>
          Подключение к AuraCloud...
        </div>
      </div>
    );
  }

  if (authState === "guest" || !user) {
    return (
      <div className="auth-shell">
        <form className="auth-card" onSubmit={handleLogin}>
          <div className="auth-header">
            <div className="brand-mark">
              <img src="/favicon.png" alt="AuraCloud" width={28} height={28} style={{ borderRadius: 7, display: "block" }} />
              <span>AuraCloud</span>
            </div>
            <button
              type="button"
              className="btn btn-icon"
              onClick={toggleThemeQuick}
              title="Переключить тему"
            >
              {theme === "light" ? <Moon size={16} /> : <Sun size={16} />}
            </button>
          </div>

          <h1 style={{ margin: "0 0 6px", fontSize: 18, fontWeight: 600 }}>Вход в хранилище</h1>
          <p style={{ margin: "0 0 20px", color: "var(--text-secondary)", fontSize: 13 }}>
            Введите учётные данные пользователя AuraCloud.
          </p>

          {loginError && (
            <div className="alert alert-danger" style={{ marginBottom: 16 }}>
              {loginError}
            </div>
          )}

          <div style={{ display: "flex", flexDirection: "column", gap: 14 }}>
            <div className="field-group">
              <label className="field-label" htmlFor="login-username">
                Логин
              </label>
              <input
                id="login-username"
                className="input"
                autoFocus
                autoComplete="username"
                value={loginUser}
                onChange={(e) => setLoginUser(e.target.value)}
                placeholder="Имя пользователя"
              />
            </div>

            <div className="field-group">
              <label className="field-label" htmlFor="login-password">
                Пароль
              </label>
              <input
                id="login-password"
                className="input"
                type="password"
                autoComplete="current-password"
                value={loginPass}
                onChange={(e) => setLoginPass(e.target.value)}
                placeholder="Пароль"
              />
            </div>

            <button className="btn btn-primary" type="submit" disabled={loginBusy} style={{ marginTop: 4 }}>
              {loginBusy ? "Проверка..." : "Войти"}
            </button>
          </div>
        </form>
      </div>
    );
  }

  const perms = user.rootPermissions;
  const hasAll = perms.includes("*");
  const canUpload = hasAll || perms.includes("upload");
  const canDelete = hasAll || perms.includes("delete");
  const canRename = hasAll || perms.includes("rename");

  const usedPct =
    stats && stats.quotaSize > 0
      ? Math.min(100, Math.round((stats.usedBytes / stats.quotaSize) * 100))
      : stats && stats.diskTotalBytes > 0
      ? Math.min(100, Math.round(((stats.diskTotalBytes - stats.diskFreeBytes) / stats.diskTotalBytes) * 100))
      : 0;

  const selectSection = (next: NavSection) => {
    setSection(next);
    setMobileMenu(false);
  };

  return (
    <div className="app-shell">
      {mobileMenu && <div className="sidebar-backdrop" onClick={() => setMobileMenu(false)} />}

      <aside className={`sidebar ${mobileMenu ? "open" : ""}`}>
        <div className="sidebar-top">
          <div className="brand-mark">
            <img src="/favicon.png" alt="AuraCloud" width={28} height={28} style={{ borderRadius: 7, display: "block" }} />
            <span>AuraCloud</span>
          </div>

          <div style={{ display: "flex", gap: 4 }}>
            <button
              className="btn btn-icon btn-sm"
              onClick={toggleThemeQuick}
              title={theme === "light" ? "Тёмная тема" : "Светлая тема"}
            >
              {theme === "light" ? <Moon size={15} /> : <Sun size={15} />}
            </button>
            {mobileMenu && (
              <button className="btn btn-icon btn-sm mobile-only" onClick={() => setMobileMenu(false)} aria-label="Закрыть меню" title="Закрыть меню">
                <X size={15} />
              </button>
            )}
          </div>
        </div>

        <nav className="nav-scroll" aria-label="Навигация">
          <div>
            <div className="nav-group-label">Хранилище</div>
            <div className="nav-list">
              <button
                className={`nav-item ${section === "files" ? "active" : ""}`}
                onClick={() => selectSection("files")}
              >
                <FolderOpen size={17} strokeWidth={1.75} />
                <span>Мои файлы</span>
              </button>
              <button
                className={`nav-item ${section === "passwords" ? "active" : ""}`}
                onClick={() => selectSection("passwords")}
              >
                <KeyRound size={17} strokeWidth={1.75} />
                <span>Пароли</span>
              </button>
              <button
                className={`nav-item ${section === "shares" ? "active" : ""}`}
                onClick={() => selectSection("shares")}
              >
                <Link2 size={17} strokeWidth={1.75} />
                <span>Общие ссылки</span>
              </button>
              <button
                className={`nav-item ${section === "connect" ? "active" : ""}`}
                onClick={() => selectSection("connect")}
              >
                <Smartphone size={17} strokeWidth={1.75} />
                <span>Подключить устройство</span>
              </button>
            </div>
          </div>

          {user.isAdmin && (
            <div>
              <div className="nav-group-label">Администрирование</div>
              <div className="nav-list">
                <button
                  className={`nav-item ${section === "admin-users" ? "active" : ""}`}
                  onClick={() => selectSection("admin-users")}
                >
                  <Users size={17} strokeWidth={1.75} />
                  <span>Пользователи</span>
                </button>
                <button
                  className={`nav-item ${section === "admin-activity" ? "active" : ""}`}
                  onClick={() => selectSection("admin-activity")}
                >
                  <Activity size={17} strokeWidth={1.75} />
                  <span>Активность и защита</span>
                </button>
                <button
                  className={`nav-item ${section === "admin-system" ? "active" : ""}`}
                  onClick={() => selectSection("admin-system")}
                >
                  <Server size={17} strokeWidth={1.75} />
                  <span>Система и обновления</span>
                </button>
              </div>
            </div>
          )}
        </nav>

        <div className="sidebar-footer">
          {stats && (
            <div className="quota-box">
              <div className="quota-row">
                <span style={{ color: "var(--text-secondary)" }}>
                  {stats.quotaSize > 0
                    ? "Квота"
                    : stats.disks && stats.disks.length > 1
                    ? `Диски (${stats.disks.length})`
                    : "Диск сервера"}
                </span>
                <span className="tabular" style={{ fontWeight: 600 }}>
                  {stats.quotaSize > 0
                    ? `${formatBytes(stats.usedBytes)} / ${formatBytes(stats.quotaSize)}`
                    : stats.diskTotalBytes > 0
                    ? `Свободно ${formatBytes(stats.diskFreeBytes)}`
                    : formatBytes(stats.usedBytes)}
                </span>
              </div>
              <div className="progress-track">
                <div className="progress-fill" style={{ width: `${usedPct}%` }} />
              </div>
              {stats.disks && stats.disks.length > 1 && (
                <div style={{ display: "flex", flexDirection: "column", gap: 4, marginTop: 8 }}>
                  {stats.disks.map((d) => (
                    <div key={d.root} className="quota-row" style={{ fontSize: 11.5 }}>
                      <span style={{ color: "var(--text-muted)", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap" }}>
                        {d.label}
                      </span>
                      <span className="tabular" style={{ color: "var(--text-secondary)", whiteSpace: "nowrap" }}>
                        {formatBytes(d.freeBytes)} / {formatBytes(d.totalBytes)}
                      </span>
                    </div>
                  ))}
                </div>
              )}
            </div>
          )}

          <div className="user-row">
            <div className="user-meta">
              <span className="user-name">{user.username}</span>
              <span className="user-role">{user.isAdmin ? "Администратор" : "Пользователь"}</span>
            </div>
            <button className="btn btn-icon btn-sm" onClick={() => void handleLogout()} title="Выйти">
              <LogOut size={15} />
            </button>
          </div>
        </div>
      </aside>

      <div className="main-area">
        <header className="topbar">
          <div className="topbar-left">
            <button
              className="btn btn-icon mobile-only"
              onClick={() => setMobileMenu(true)}
              aria-label="Открыть меню"
            >
              <Menu size={18} />
            </button>
            <h1 className="topbar-title">{pageTitle[section]}</h1>
          </div>

          <div className="topbar-actions">
            {stats?.version && (
              <span className="tabular hide-sm" style={{ fontSize: 12, color: "var(--text-muted)" }}>
                v{stats.version}
              </span>
            )}
          </div>
        </header>

        <main className="content-scroll">
          {section === "files" && (
            <FilesView
              canUpload={canUpload}
              canDelete={canDelete}
              canRename={canRename}
              notify={notify}
              onStorageChanged={refreshStats}
            />
          )}
          {section === "passwords" && (
            <PasswordsView username={user.username} publicWebUrl={publicWebUrl} notify={notify} />
          )}
          {section === "shares" && <SharesView notify={notify} />}
          {section === "connect" && <ConnectView notify={notify} />}
          {section === "admin-users" && user.isAdmin && (
            <AdminUsersView currentUsername={user.username} notify={notify} />
          )}
          {section === "admin-activity" && user.isAdmin && <AdminActivityView notify={notify} />}
          {section === "admin-system" && user.isAdmin && (
            <AdminSystemView
              currentUsername={user.username}
              notify={notify}
              onStorageChanged={() => {
                void bootstrap();
              }}
            />
          )}
        </main>
      </div>

      {toasts.length > 0 && (
        <div className="toast-stack" role="status" aria-live="polite">
          {toasts.map((t) => (
            <div key={t.id} className="toast">
              {t.text}
            </div>
          ))}
        </div>
      )}
    </div>
  );
}
export default App;
