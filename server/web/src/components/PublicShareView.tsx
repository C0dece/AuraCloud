import { useCallback, useEffect, useRef, useState } from "react";
import {
  Archive,
  ArrowLeft,
  ChevronRight,
  Cloud,
  Copy,
  Download,
  Home,
  Lock,
  Moon,
  RefreshCw,
  Sun,
  Upload
} from "lucide-react";
import { formatBytes, formatDate } from "../api";
import type { FileEntryDto, ThemeMode } from "../types";
import { FileIcon } from "./FileIcon";

interface PublicSharePayload {
  id: string;
  name: string;
  locked: boolean;
  hasPassword?: boolean;
  allowWrite?: boolean;
  expiresAt?: number;
  isSingleFile?: boolean;
  singleFile?: FileEntryDto;
  rootIndex?: number;
  currentSub?: string;
  rootCount?: number;
  entries?: FileEntryDto[];
  error?: string;
}

export function PublicShareView({
  shareId,
  theme,
  onToggleTheme
}: {
  shareId: string;
  theme: ThemeMode;
  onToggleTheme: () => void;
}) {
  const [data, setData] = useState<PublicSharePayload | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [loading, setLoading] = useState(true);

  const storageKey = `auracloud_share_token_${shareId}`;
  const [token, setToken] = useState<string>(() => sessionStorage.getItem(storageKey) || "");
  const [password, setPassword] = useState("");
  const [unlockBusy, setUnlockBusy] = useState(false);

  const [rootIndex, setRootIndex] = useState<number>(0);
  const [subPath, setSubPath] = useState<string>("");
  const [zipPct, setZipPct] = useState<number | null>(null);
  const [uploading, setUploading] = useState(false);
  const [notice, setNotice] = useState<string | null>(null);
  const uploadRef = useRef<HTMLInputElement>(null);

  const showNotice = (msg: string) => {
    setNotice(msg);
    setTimeout(() => setNotice((prev) => (prev === msg ? null : prev)), 3200);
  };

  const loadShare = useCallback(
    async (rIdx = rootIndex, sub = subPath, tok = token) => {
      setLoading(true);
      setError(null);
      try {
        const qs = new URLSearchParams();
        if (rIdx >= 0) qs.set("root", String(rIdx));
        if (sub) qs.set("sub", sub);
        if (tok) qs.set("token", tok);
        const resp = await fetch(`/api/public/shares/${encodeURIComponent(shareId)}?${qs.toString()}`);
        const json = (await resp.json().catch(() => ({}))) as PublicSharePayload;
        if (!resp.ok) {
          setError(json.error || `Ошибка доступа (${resp.status})`);
          setData(null);
          return;
        }
        setData(json);
        if (typeof json.rootIndex === "number") setRootIndex(json.rootIndex);
        if (typeof json.currentSub === "string") setSubPath(json.currentSub);
      } catch (e) {
        setError(e instanceof Error ? e.message : "Не удалось загрузить ссылку.");
      } finally {
        setLoading(false);
      }
    },
    [shareId, rootIndex, subPath, token]
  );

  useEffect(() => {
    void loadShare(-1, "", token);
  }, [shareId]);

  const unlock = async (ev: React.FormEvent) => {
    ev.preventDefault();
    setUnlockBusy(true);
    setError(null);
    try {
      const resp = await fetch(`/api/public/shares/${encodeURIComponent(shareId)}/unlock`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ password })
      });
      const json = (await resp.json().catch(() => ({}))) as { token?: string; error?: string };
      if (!resp.ok || !json.token) {
        setError(json.error || "Неверный пароль");
        return;
      }
      sessionStorage.setItem(storageKey, json.token);
      setToken(json.token);
      setPassword("");
      await loadShare(-1, "", json.token);
    } finally {
      setUnlockBusy(false);
    }
  };

  const buildDownloadUrl = (sub: string, rIdx = rootIndex) => {
    const qs = new URLSearchParams();
    if (rIdx >= 0) qs.set("root", String(rIdx));
    if (sub) qs.set("sub", sub);
    if (token) qs.set("token", token);
    return `${window.location.origin}/api/public/shares/${encodeURIComponent(shareId)}/download?${qs.toString()}`;
  };

  const startZip = async (items?: string[], customRootIdx?: number) => {
    setZipPct(0);
    try {
      const resp = await fetch(`/api/public/shares/${encodeURIComponent(shareId)}/zip/prepare`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          rootIndex: typeof customRootIdx === "number" ? customRootIdx : rootIndex,
          subPath: typeof customRootIdx === "number" ? "" : subPath,
          items: items ?? null,
          token: token || null
        })
      });
      const prep = (await resp.json().catch(() => ({}))) as { jobId?: string; error?: string };
      if (!resp.ok || !prep.jobId) throw new Error(prep.error || "Не удалось подготовить архив.");

      for (;;) {
        const stResp = await fetch(`/api/public/shares/${encodeURIComponent(shareId)}/zip/status/${encodeURIComponent(prep.jobId)}`);
        const st = (await stResp.json()) as { status: string; processedBytes: number; totalBytes: number; error?: string };
        if (st.status === "failed") throw new Error(st.error || "Ошибка сборки архива");
        const pct = st.totalBytes > 0 ? Math.min(99, Math.round((st.processedBytes / st.totalBytes) * 100)) : 50;
        setZipPct(st.status === "ready" ? 100 : pct);
        if (st.status === "ready") {
          const a = document.createElement("a");
          a.href = `/api/public/shares/${encodeURIComponent(shareId)}/zip/file/${encodeURIComponent(prep.jobId)}`;
          a.download = "";
          document.body.appendChild(a);
          a.click();
          a.remove();
          showNotice("Архив готов к скачиванию");
          break;
        }
        await new Promise((r) => setTimeout(r, 450));
      }
    } catch (e) {
      showNotice(e instanceof Error ? e.message : "Ошибка подготовки архива");
    } finally {
      setTimeout(() => setZipPct(null), 900);
    }
  };

  const handleUpload = async (files: FileList | null) => {
    if (!files || files.length === 0) return;
    setUploading(true);
    try {
      const fd = new FormData();
      for (const f of Array.from(files)) fd.append("file", f, f.name);
      const qs = new URLSearchParams();
      if (rootIndex >= 0) qs.set("root", String(rootIndex));
      if (subPath) qs.set("sub", subPath);
      if (token) qs.set("token", token);
      const resp = await fetch(`/api/public/shares/${encodeURIComponent(shareId)}/upload?${qs.toString()}`, {
        method: "POST",
        body: fd
      });
      if (!resp.ok) throw new Error("Не удалось загрузить файлы");
      showNotice(`Загружено файлов: ${files.length}`);
      await loadShare(rootIndex, subPath);
    } catch (e) {
      showNotice(e instanceof Error ? e.message : "Ошибка загрузки");
    } finally {
      setUploading(false);
    }
  };

  const openEntry = (entry: FileEntryDto) => {
    if (entry.path.startsWith("root:")) {
      const idx = Number(entry.path.slice(5));
      if (entry.isDir) {
        void loadShare(idx, "");
      } else {
        window.location.href = buildDownloadUrl("", idx);
      }
      return;
    }
    if (entry.isDir) {
      void loadShare(rootIndex, entry.path);
    } else {
      window.location.href = buildDownloadUrl(entry.path);
    }
  };

  const crumbs = subPath ? subPath.split("/").filter(Boolean) : [];

  return (
    <div style={{ minHeight: "100%", background: "var(--bg-app)", color: "var(--text-primary)", display: "flex", flexDirection: "column" }}>
      <header className="topbar" style={{ padding: "0 24px" }}>
        <div className="topbar-left">
          <div className="brand-mark">
            <span className="brand-icon"><Cloud size={18} strokeWidth={1.8} /></span>
            <span>AuraCloud</span>
          </div>
          {data?.name && (
            <span style={{ color: "var(--text-secondary)", fontSize: 13.5 }}>· {data.name}</span>
          )}
        </div>
        <div className="topbar-actions">
          <button className="btn btn-icon btn-sm" onClick={onToggleTheme} title="Переключить тему" aria-label="Сменить тему">
            {theme === "light" ? <Moon size={15} /> : <Sun size={15} />}
          </button>
          <a className="btn btn-sm" href="/">Войти</a>
        </div>
      </header>

      <main style={{ flex: 1, padding: 24 }}>
        <div className="content-inner" style={{ maxWidth: 960 }}>
          {loading ? (
            <div className="surface surface-pad">
              <div className="empty-state"><p>Загрузка общей ссылки...</p></div>
            </div>
          ) : error ? (
            <div className="surface surface-pad">
              <div className="alert alert-danger">{error}</div>
            </div>
          ) : data?.locked ? (
            <div className="surface surface-pad" style={{ maxWidth: 420, margin: "40px auto", width: "100%" }}>
              <div style={{ display: "flex", alignItems: "center", gap: 10, marginBottom: 12 }}>
                <span className="brand-icon"><Lock size={17} /></span>
                <div>
                  <h2 className="section-title">{data.name || "Защищённая ссылка"}</h2>
                  <p className="section-sub">Для доступа к файлам введите пароль.</p>
                </div>
              </div>
              <form onSubmit={unlock} style={{ display: "flex", flexDirection: "column", gap: 12 }}>
                <input
                  className="input"
                  type="password"
                  autoFocus
                  value={password}
                  onChange={(e) => setPassword(e.target.value)}
                  placeholder="Пароль"
                />
                <button className="btn btn-primary" type="submit" disabled={unlockBusy || !password}>
                  {unlockBusy ? "Проверка..." : "Открыть"}
                </button>
              </form>
            </div>
          ) : data?.isSingleFile && data.singleFile ? (
            <div className="surface surface-pad" style={{ maxWidth: 560, margin: "24px auto", width: "100%" }}>
              <div style={{ display: "flex", alignItems: "center", gap: 14, marginBottom: 18 }}>
                <FileIcon category={data.singleFile.category} size={36} />
                <div style={{ minWidth: 0, flex: 1 }}>
                  <h2 className="section-title" style={{ wordBreak: "break-word" }}>{data.singleFile.name}</h2>
                  <div className="tabular" style={{ fontSize: 13, color: "var(--text-secondary)", marginTop: 4 }}>
                    {formatBytes(data.singleFile.size)} · Изменён: {formatDate(data.singleFile.modifiedAt)}
                  </div>
                </div>
              </div>
              <div className="toolbar-group">
                <a className="btn btn-primary" href={buildDownloadUrl("")} download={data.singleFile.name}>
                  <Download size={16} /> Скачать файл
                </a>
                <button
                  className="btn"
                  onClick={() => {
                    void navigator.clipboard.writeText(buildDownloadUrl(""));
                    showNotice("Прямая ссылка для скачивания скопирована");
                  }}
                >
                  <Copy size={15} /> Прямая ссылка
                </button>
              </div>
              <p className="section-sub" style={{ marginTop: 14 }}>
                Поддерживается докачка при обрыве (HTTP Range). Регистрация не требуется.
              </p>
            </div>
          ) : data ? (
            <>
              <div className="surface surface-pad">
                <div className="section-head">
                  <div>
                    <h2 className="section-title">{data.name}</h2>
                    <p className="section-sub">
                      Публичный доступ к файлам на сервере AuraCloud{data.allowWrite ? " (разрешена загрузка)" : ""}.
                    </p>
                  </div>
                  <div className="toolbar-group">
                    {data.allowWrite && (
                      <>
                        <input
                          ref={uploadRef}
                          type="file"
                          multiple
                          hidden
                          onChange={(e) => void handleUpload(e.target.files)}
                        />
                        <button className="btn btn-sm" onClick={() => uploadRef.current?.click()} disabled={uploading}>
                          <Upload size={14} /> {uploading ? "Загрузка..." : "Загрузить файлы"}
                        </button>
                      </>
                    )}
                    <button className="btn btn-primary btn-sm" onClick={() => void startZip()} disabled={zipPct !== null}>
                      <Archive size={14} /> Скачать всё (ZIP)
                    </button>
                    <button className="btn btn-icon btn-sm" onClick={() => void loadShare(rootIndex, subPath)} title="Обновить">
                      <RefreshCw size={14} />
                    </button>
                  </div>
                </div>

                {zipPct !== null && (
                  <div style={{ marginTop: 12, display: "flex", flexDirection: "column", gap: 6 }}>
                    <div className="quota-row">
                      <span>Подготовка архива ZIP...</span>
                      <span className="tabular">{zipPct}%</span>
                    </div>
                    <div className="progress-track">
                      <div className="progress-fill" style={{ width: `${zipPct}%` }} />
                    </div>
                  </div>
                )}

                <div className="explorer-nav-row" style={{ marginTop: 14 }}>
                  <button
                    className="btn btn-icon btn-sm"
                    disabled={!subPath && (data.rootCount ?? 1) <= 1}
                    onClick={() => {
                      if (crumbs.length > 0) {
                        void loadShare(rootIndex, crumbs.slice(0, -1).join("/"));
                      } else if ((data.rootCount ?? 1) > 1 && rootIndex >= 0) {
                        void loadShare(-1, "");
                      }
                    }}
                    title="Наверх"
                  >
                    <ArrowLeft size={14} />
                  </button>
                  <div className="address-bar">
                    <nav className="breadcrumbs">
                      <button
                        className={`crumb-btn ${!subPath ? "current" : ""}`}
                        onClick={() => void loadShare((data.rootCount ?? 1) > 1 ? -1 : 0, "")}
                      >
                        <Home size={14} /> Общая папка
                      </button>
                      {crumbs.map((seg, i) => {
                        const targetSub = crumbs.slice(0, i + 1).join("/");
                        return (
                          <span key={targetSub} style={{ display: "inline-flex", alignItems: "center", gap: 2 }}>
                            <ChevronRight size={14} style={{ color: "var(--text-muted)" }} />
                            <button
                              className={`crumb-btn ${i === crumbs.length - 1 ? "current" : ""}`}
                              onClick={() => void loadShare(rootIndex, targetSub)}
                            >
                              <span className="crumb-text">{seg}</span>
                            </button>
                          </span>
                        );
                      })}
                    </nav>
                  </div>
                </div>
              </div>

              <div className="surface">
                {!data.entries || data.entries.length === 0 ? (
                  <div className="empty-state">
                    <p>Папка пуста.</p>
                  </div>
                ) : (
                  <div className="file-table-wrap">
                    <table className="file-table responsive-cards">
                      <thead>
                        <tr>
                          <th style={{ width: "100%" }}>Имя</th>
                          <th className="nowrap">Размер</th>
                          <th className="nowrap hide-sm">Изменён</th>
                          <th style={{ textAlign: "right" }}>Действия</th>
                        </tr>
                      </thead>
                      <tbody>
                        {data.entries.map((item) => (
                          <tr
                            key={item.path}
                            className="file-row"
                            onDoubleClick={() => openEntry(item)}
                            onClick={() => { if (item.isDir) openEntry(item); }}
                          >
                            <td data-label="Имя" style={{ width: "100%", maxWidth: 0 }}>
                              <div className="file-name-cell">
                                <FileIcon category={item.category} />
                                <span className="file-name-text" title={item.name}>{item.name}</span>
                              </div>
                            </td>
                            <td data-label="Размер" className="tabular nowrap" style={{ color: "var(--text-secondary)" }}>
                              {item.isDir ? "Папка" : formatBytes(item.size)}
                            </td>
                            <td data-label="Изменён" className="tabular nowrap hide-sm" style={{ color: "var(--text-secondary)" }}>
                              {formatDate(item.modifiedAt)}
                            </td>
                            <td onClick={(e) => e.stopPropagation()}>
                              <div className="row-actions">
                                {item.isDir ? (
                                  <button
                                    className="btn btn-sm"
                                    onClick={() => {
                                      if (item.path.startsWith("root:")) {
                                        void startZip(undefined, Number(item.path.slice(5)));
                                      } else {
                                        void startZip([item.path]);
                                      }
                                    }}
                                    title="Скачать папку (ZIP)"
                                  >
                                    <Archive size={14} /> ZIP
                                  </button>
                                ) : (
                                  <a
                                    className="btn btn-primary btn-sm"
                                    href={item.path.startsWith("root:") ? buildDownloadUrl("", Number(item.path.slice(5))) : buildDownloadUrl(item.path)}
                                    download={item.name}
                                  >
                                    <Download size={14} /> Скачать
                                  </a>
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
            </>
          ) : null}
        </div>
      </main>

      {notice && (
        <div className="toast-stack" role="status" aria-live="polite">
          <div className="toast">{notice}</div>
        </div>
      )}
    </div>
  );
}
