import { useEffect, useState } from "react";
import { ArrowLeft, Check, FolderOpen, Home, X } from "lucide-react";
import { api, formatBytes } from "../api";
import type { FileEntryDto } from "../types";
import { FileIcon } from "./FileIcon";

interface ShareCreateModalProps {
  initialPath: string;
  initialName?: string;
  allowEditPath?: boolean;
  onCreated: () => void;
  onClose: () => void;
  notify: (msg: string) => void;
}

export function ShareCreateModal({
  initialPath,
  initialName = "",
  allowEditPath = false,
  onCreated,
  onClose,
  notify
}: ShareCreateModalProps) {
  const [path, setPath] = useState(initialPath || "/");
  const [name, setName] = useState(initialName);
  const [days, setDays] = useState("7");
  const [maxTokens, setMaxTokens] = useState("0");
  const [password, setPassword] = useState("");
  const [write, setWrite] = useState(false);
  const [busy, setBusy] = useState(false);
  const [pickerOpen, setPickerOpen] = useState(false);
  const [pickPath, setPickPath] = useState("/");
  const [pickEntries, setPickEntries] = useState<FileEntryDto[]>([]);
  const [pickLoading, setPickLoading] = useState(false);

  const loadPickDir = async (dirPath: string) => {
    setPickLoading(true);
    try {
      const res = await api.listFiles(dirPath);
      setPickPath(res.currentPath || "/");
      setPickEntries(res.items ?? []);
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось открыть каталог");
    } finally {
      setPickLoading(false);
    }
  };

  useEffect(() => {
    if (pickerOpen) void loadPickDir(path || "/");
  }, [pickerOpen]);

  const applyPickedPath = (chosenPath: string) => {
    setPath(chosenPath);
    if (!name.trim()) {
      const tail = chosenPath.split("/").filter(Boolean).pop();
      if (tail) setName(tail);
    }
    setPickerOpen(false);
  };

  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") onClose();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [onClose]);

  const submit = async () => {
    const cleanPath = path.trim() || "/";
    setBusy(true);
    try {
      const daysNum = Number(days);
      const maxT = Number(maxTokens);
      const expiresAtUnixMs = daysNum > 0 ? Date.now() + daysNum * 86_400_000 : 0;
      const res = await api.createShare({
        name: name.trim() || cleanPath.split("/").filter(Boolean).pop() || "Общий доступ",
        paths: [cleanPath],
        scope: write ? ["read", "write"] : ["read"],
        password: password || undefined,
        expiresAtUnixMs,
        maxTokens: maxT > 0 ? maxT : 0
      });
      const shareUrl = `${res.publicBaseUrl.replace(/\/$/, "")}/web/shares/${res.share.id}`;
      try {
        await navigator.clipboard.writeText(shareUrl);
        notify("Общая ссылка создана и скопирована в буфер обмена");
      } catch {
        notify("Общая ссылка создана");
      }
      onCreated();
      onClose();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось создать ссылку");
    } finally {
      setBusy(false);
    }
  };

  return (
    <div className="modal-backdrop" onClick={onClose}>
      <div className="modal-box" role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
        <div className="modal-head">
          <h3>{allowEditPath ? "Новая общая ссылка" : `Поделиться: ${initialName || initialPath}`}</h3>
          <button className="btn btn-icon btn-sm" onClick={onClose} aria-label="Закрыть">
            <X size={16} />
          </button>
        </div>

        <div className="modal-body">
          {allowEditPath && (
            <div className="field-group">
              <label className="field-label">Файл или папка в хранилище</label>
              <div style={{ display: "flex", gap: 8 }}>
                <input
                  className="input mono"
                  autoFocus
                  value={path}
                  onChange={(e) => setPath(e.target.value)}
                  placeholder="/Папка/Файл"
                />
                <button type="button" className="btn" onClick={() => setPickerOpen(true)} title="Выбрать файл или папку">
                  <FolderOpen size={15} /> Выбрать…
                </button>
              </div>
            </div>
          )}

          <div className="field-group">
            <label className="field-label">Название ссылки</label>
            <input
              className="input"
              autoFocus={!allowEditPath}
              value={name}
              onChange={(e) => setName(e.target.value)}
              placeholder="Например: Документы или Фото"
            />
          </div>

          <div className="form-grid-2">
            <div className="field-group">
              <label className="field-label">Срок (дней, 0 — бессрочно)</label>
              <input
                className="input tabular"
                type="number"
                min={0}
                value={days}
                onChange={(e) => setDays(e.target.value)}
              />
            </div>

            <div className="field-group">
              <label className="field-label">Лимит переходов (0 — ∞)</label>
              <input
                className="input tabular"
                type="number"
                min={0}
                value={maxTokens}
                onChange={(e) => setMaxTokens(e.target.value)}
              />
            </div>
          </div>

          <div className="toolbar-group" style={{ gap: 6 }}>
            {[
              { label: "Бессрочно", val: "0" },
              { label: "24 часа", val: "1" },
              { label: "7 дней", val: "7" },
              { label: "30 дней", val: "30" }
            ].map((p) => (
              <button
                key={p.val}
                type="button"
                className={`btn btn-sm ${days === p.val ? "btn-primary" : ""}`}
                onClick={() => setDays(p.val)}
              >
                {p.label}
              </button>
            ))}
          </div>

          <div className="field-group">
            <label className="field-label">Пароль (необязательно)</label>
            <input
              className="input"
              type="password"
              value={password}
              onChange={(e) => setPassword(e.target.value)}
              placeholder="Без пароля"
            />
          </div>

          <label style={{ display: "flex", alignItems: "center", gap: 8, cursor: "pointer" }}>
            <input
              type="checkbox"
              checked={write}
              onChange={(e) => setWrite(e.target.checked)}
            />
            Разрешить загрузку файлов по ссылке
          </label>
        </div>

        <div className="modal-foot">
          <button className="btn" onClick={onClose} disabled={busy}>
            Отмена
          </button>
          <button className="btn btn-primary" onClick={() => void submit()} disabled={busy}>
            {busy ? "Создание..." : "Создать и скопировать"}
          </button>
        </div>
      </div>

      {pickerOpen && (
        <div className="modal-backdrop" onClick={() => setPickerOpen(false)} style={{ zIndex: 70 }}>
          <div className="modal-box" style={{ width: "min(94vw, 560px)" }} role="dialog" aria-modal="true" onClick={(e) => e.stopPropagation()}>
            <div className="modal-head">
              <h3>Выбор файла или папки</h3>
              <button className="btn btn-icon btn-sm" onClick={() => setPickerOpen(false)} aria-label="Закрыть">
                <X size={15} />
              </button>
            </div>
            <div className="modal-body" style={{ gap: 12 }}>
              <div className="toolbar-group">
                <button
                  type="button"
                  className="btn btn-icon btn-sm"
                  disabled={pickPath === "/"}
                  onClick={() => {
                    const segs = pickPath.split("/").filter(Boolean);
                    segs.pop();
                    void loadPickDir(segs.length ? `/${segs.join("/")}` : "/");
                  }}
                  title="На уровень вверх"
                >
                  <ArrowLeft size={14} />
                </button>
                <button type="button" className="btn btn-sm" onClick={() => void loadPickDir("/")}>
                  <Home size={14} /> Корень
                </button>
                <span className="mono" style={{ fontSize: 12.5, color: "var(--text-secondary)", overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", flex: 1 }}>
                  {pickPath}
                </span>
              </div>

              <div style={{ maxHeight: 300, overflowY: "auto", border: "1px solid var(--border-subtle)", borderRadius: 8 }}>
                {pickLoading ? (
                  <div style={{ padding: 16, color: "var(--text-secondary)", fontSize: 13 }}>Загрузка...</div>
                ) : pickEntries.length === 0 ? (
                  <div style={{ padding: 16, color: "var(--text-secondary)", fontSize: 13 }}>Папка пуста.</div>
                ) : (
                  pickEntries.map((entry) => (
                    <div
                      key={entry.path}
                      style={{
                        display: "flex",
                        alignItems: "center",
                        justifyContent: "space-between",
                        gap: 8,
                        padding: "8px 12px",
                        borderBottom: "1px solid var(--border-subtle)",
                        cursor: "pointer"
                      }}
                      onClick={() => {
                        if (entry.isDir) void loadPickDir(entry.path);
                        else applyPickedPath(entry.path);
                      }}
                    >
                      <div style={{ display: "flex", alignItems: "center", gap: 10, minWidth: 0, flex: 1 }}>
                        <FileIcon category={entry.category} />
                        <span style={{ overflow: "hidden", textOverflow: "ellipsis", whiteSpace: "nowrap", fontSize: 13.5 }}>
                          {entry.name}
                        </span>
                      </div>
                      <div style={{ display: "flex", alignItems: "center", gap: 8, flexShrink: 0 }} onClick={(e) => e.stopPropagation()}>
                        <span className="tabular" style={{ fontSize: 12, color: "var(--text-muted)" }}>
                          {entry.isDir ? "Папка" : formatBytes(entry.size)}
                        </span>
                        <button
                          type="button"
                          className="btn btn-sm"
                          onClick={() => applyPickedPath(entry.path)}
                        >
                          <Check size={13} /> Выбрать
                        </button>
                      </div>
                    </div>
                  ))
                )}
              </div>
            </div>
            <div className="modal-foot">
              <button type="button" className="btn" onClick={() => setPickerOpen(false)}>Отмена</button>
              <button type="button" className="btn btn-primary" onClick={() => applyPickedPath(pickPath)}>
                Выбрать текущую папку
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
