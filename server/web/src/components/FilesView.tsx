import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  Archive,
  CheckSquare,
  ChevronRight,
  Copy,
  Download,
  Eye,
  FolderInput,
  FolderPlus,
  Grid2x2,
  Home,
  List,
  Pencil,
  RefreshCw,
  Search,
  Share2,
  Square,
  Trash2,
  Upload,
  X
} from "lucide-react";
import { api, formatBytes, formatDate } from "../api";
import type { FileEntryDto } from "../types";
import { FileIcon } from "./FileIcon";

interface FilesViewProps {
  canUpload: boolean;
  canDelete: boolean;
  canRename: boolean;
  notify: (msg: string) => void;
  onStorageChanged: () => void;
}

type ActiveModal =
  | { type: "mkdir"; name: string }
  | { type: "rename"; item: FileEntryDto; newName: string }
  | { type: "move"; item: FileEntryDto; targetPath: string; isCopy: boolean }
  | { type: "share"; item: FileEntryDto; name: string; password: string; write: boolean; days: string }
  | { type: "delete"; items: FileEntryDto[] }
  | { type: "preview"; item: FileEntryDto; textContent?: string; loadingText?: boolean }
  | null;

export function FilesView({
  canUpload,
  canDelete,
  canRename,
  notify,
  onStorageChanged
}: FilesViewProps) {
  const [currentPath, setCurrentPath] = useState("/");
  const [items, setItems] = useState<FileEntryDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [viewMode, setViewMode] = useState<"list" | "grid">("list");
  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [dragging, setDragging] = useState(false);
  const [uploadPct, setUploadPct] = useState<number | null>(null);
  const [modal, setModal] = useState<ActiveModal>(null);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const folderInputRef = useRef<HTMLInputElement>(null);

  const loadDir = useCallback(async (path: string, query?: string) => {
    setLoading(true);
    setError(null);
    try {
      const q = query?.trim();
      const res = await api.listFiles(path, q || undefined, Boolean(q));
      setCurrentPath(res.currentPath);
      setItems(res.items);
      setSelected(new Set());
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить содержимое папки.");
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    const t = setTimeout(() => {
      void loadDir(currentPath, search);
    }, search ? 260 : 0);
    return () => clearTimeout(t);
  }, [currentPath, search, loadDir]);

  const breadcrumbs = useMemo(() => {
    const parts = currentPath.split("/").filter(Boolean);
    return parts.map((name, i) => ({
      name,
      path: "/" + parts.slice(0, i + 1).join("/")
    }));
  }, [currentPath]);

  const navigate = (path: string) => {
    setSearch("");
    setCurrentPath(path || "/");
  };

  const openEntry = (item: FileEntryDto) => {
    if (item.isDir) {
      navigate(item.path);
      return;
    }
    if (["image", "video", "audio", "pdf", "text"].includes(item.category)) {
      if (item.category === "text") {
        setModal({ type: "preview", item, loadingText: true });
        fetch(api.downloadUrl(item.path, true), { credentials: "include" })
          .then(async (r) => {
            if (!r.ok) throw new Error("Не удалось прочитать файл.");
            const txt = await r.text();
            setModal({ type: "preview", item, textContent: txt.slice(0, 300_000), loadingText: false });
          })
          .catch(() => {
            setModal({ type: "preview", item, textContent: "Не удалось загрузить содержимое.", loadingText: false });
          });
      } else {
        setModal({ type: "preview", item });
      }
      return;
    }
    window.open(api.downloadUrl(item.path), "_blank");
  };

  const toggleSelect = (path: string) => {
    setSelected((prev) => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
  };

  const toggleSelectAll = () => {
    if (selected.size === items.length) {
      setSelected(new Set());
    } else {
      setSelected(new Set(items.map((i) => i.path)));
    }
  };

  const handleUploadItems = async (entries: Array<{ file: File; relativePath?: string }>) => {
    if (entries.length === 0) return;
    setUploadPct(0);
    try {
      await api.uploadFiles(currentPath, entries, setUploadPct);
      notify(`Загружено объектов: ${entries.length}`);
      await loadDir(currentPath, search);
      onStorageChanged();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Ошибка загрузки файлов");
    } finally {
      setUploadPct(null);
    }
  };

  const readDroppedEntry = async (entry: FileSystemEntry, prefix = ""): Promise<Array<{ file: File; relativePath: string }>> => {
    if (entry.isFile) {
      const file = await new Promise<File>((resolve, reject) => {
        (entry as FileSystemFileEntry).file(resolve, reject);
      });
      return [{ file, relativePath: prefix ? `${prefix}/${file.name}` : file.name }];
    }
    if (entry.isDirectory) {
      const reader = (entry as FileSystemDirectoryEntry).createReader();
      const children: FileSystemEntry[] = [];
      let batch: FileSystemEntry[];
      do {
        batch = await new Promise<FileSystemEntry[]>((resolve, reject) => reader.readEntries(resolve, reject));
        children.push(...batch);
      } while (batch.length > 0);

      const out: Array<{ file: File; relativePath: string }> = [];
      const nextPrefix = prefix ? `${prefix}/${entry.name}` : entry.name;
      for (const child of children) {
        out.push(...(await readDroppedEntry(child, nextPrefix)));
      }
      return out;
    }
    return [];
  };

  const onDrop = async (ev: React.DragEvent) => {
    ev.preventDefault();
    setDragging(false);
    if (!canUpload) return;

    const dtItems = Array.from(ev.dataTransfer.items ?? []);
    const collected: Array<{ file: File; relativePath?: string }> = [];

    for (const item of dtItems) {
      const entry = item.webkitGetAsEntry?.();
      if (entry) {
        collected.push(...(await readDroppedEntry(entry)));
      } else {
        const f = item.getAsFile();
        if (f) collected.push({ file: f, relativePath: f.name });
      }
    }
    if (collected.length === 0 && ev.dataTransfer.files.length > 0) {
      for (const f of Array.from(ev.dataTransfer.files)) {
        collected.push({ file: f, relativePath: f.name });
      }
    }
    await handleUploadItems(collected);
  };

  const selectedEntries = useMemo(
    () => items.filter((i) => selected.has(i.path)),
    [items, selected]
  );

  const joinPath = (dir: string, name: string) =>
    `${dir === "/" ? "" : dir.replace(/\/$/, "")}/${name.replace(/^\/+/, "")}`;

  const submitModal = async () => {
    if (!modal) return;
    try {
      if (modal.type === "mkdir") {
        const clean = modal.name.trim();
        if (!clean) return;
        await api.mkdir(joinPath(currentPath, clean));
        notify(`Папка «${clean}» создана`);
        setModal(null);
        await loadDir(currentPath, search);
      } else if (modal.type === "rename") {
        const clean = modal.newName.trim();
        if (!clean || clean === modal.item.name) return;
        const parent = modal.item.path.split("/").slice(0, -1).join("/") || "/";
        await api.rename(modal.item.path, joinPath(parent, clean));
        notify("Объект переименован");
        setModal(null);
        await loadDir(currentPath, search);
      } else if (modal.type === "move") {
        const target = modal.targetPath.trim();
        if (!target) return;
        if (modal.isCopy) {
          await api.copy(modal.item.path, target);
          notify("Копия создана");
        } else {
          await api.rename(modal.item.path, target);
          notify("Перемещено");
        }
        setModal(null);
        await loadDir(currentPath, search);
        onStorageChanged();
      } else if (modal.type === "share") {
        const daysNum = Number(modal.days);
        const expiresAtUnixMs = daysNum > 0 ? Date.now() + daysNum * 86_400_000 : 0;
        const res = await api.createShare({
          name: modal.name.trim() || modal.item.name,
          paths: [modal.item.path],
          scope: modal.write ? ["read", "write"] : ["read"],
          password: modal.password || undefined,
          expiresAtUnixMs
        });
        const shareUrl = `${res.publicBaseUrl.replace(/\/$/, "")}/web/shares/${res.share.id}`;
        await navigator.clipboard.writeText(shareUrl);
        notify("Общая ссылка создана и скопирована в буфер обмена");
        setModal(null);
      } else if (modal.type === "delete") {
        for (const it of modal.items) {
          await api.deleteItem(it.path);
        }
        notify(`Удалено объектов: ${modal.items.length}`);
        setModal(null);
        await loadDir(currentPath, search);
        onStorageChanged();
      }
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось выполнить действие");
    }
  };

  return (
    <div
      className="content-inner"
      onDragOver={(e) => {
        e.preventDefault();
        if (canUpload) setDragging(true);
      }}
      onDragLeave={(e) => {
        if (e.currentTarget === e.target) setDragging(false);
      }}
      onDrop={onDrop}
    >
      <input
        ref={fileInputRef}
        type="file"
        multiple
        hidden
        onChange={(e) => {
          const files = Array.from(e.target.files ?? []).map((file) => ({ file }));
          void handleUploadItems(files);
          e.target.value = "";
        }}
      />
      <input
        ref={folderInputRef}
        type="file"
        // @ts-expect-error webkitdirectory is standard in Chromium/Edge/Firefox
        webkitdirectory=""
        multiple
        hidden
        onChange={(e) => {
          const files = Array.from(e.target.files ?? []).map((file) => ({
            file,
            relativePath: file.webkitRelativePath || file.name
          }));
          void handleUploadItems(files);
          e.target.value = "";
        }}
      />

      <div className="surface surface-pad">
        <div className="explorer-bar">
          <nav className="breadcrumbs" aria-label="Путь к папке">
            <button
              className={`crumb-btn ${currentPath === "/" ? "current" : ""}`}
              onClick={() => navigate("/")}
            >
              <Home size={15} /> Корень
            </button>
            {breadcrumbs.map((b, idx) => (
              <span key={b.path} style={{ display: "inline-flex", alignItems: "center", gap: 4 }}>
                <ChevronRight size={14} style={{ color: "var(--text-muted)" }} />
                <button
                  className={`crumb-btn ${idx === breadcrumbs.length - 1 ? "current" : ""}`}
                  onClick={() => navigate(b.path)}
                >
                  {b.name}
                </button>
              </span>
            ))}
          </nav>

          <div className="toolbar-group">
            <div className="search-wrap">
              <Search size={15} />
              <input
                className="input"
                type="search"
                value={search}
                onChange={(e) => setSearch(e.target.value)}
                placeholder="Поиск файлов и папок..."
              />
            </div>

            {canUpload && (
              <>
                <button className="btn btn-primary" onClick={() => fileInputRef.current?.click()}>
                  <Upload size={15} /> Загрузить
                </button>
                <button className="btn hide-sm" onClick={() => folderInputRef.current?.click()}>
                  <FolderInput size={15} /> Папку
                </button>
                <button className="btn" onClick={() => setModal({ type: "mkdir", name: "" })}>
                  <FolderPlus size={15} /> Новая папка
                </button>
              </>
            )}

            <button
              className="btn btn-icon"
              onClick={() => setViewMode((v) => (v === "list" ? "grid" : "list"))}
              title={viewMode === "list" ? "Плиткой" : "Списком"}
            >
              {viewMode === "list" ? <Grid2x2 size={16} /> : <List size={16} />}
            </button>

            <button className="btn btn-icon" onClick={() => void loadDir(currentPath, search)} title="Обновить">
              <RefreshCw size={15} />
            </button>
          </div>
        </div>

        {uploadPct !== null && (
          <div style={{ marginTop: 12, display: "flex", flexDirection: "column", gap: 6 }}>
            <div className="quota-row">
              <span>Загрузка файлов на сервер...</span>
              <span className="tabular">{uploadPct}%</span>
            </div>
            <div className="progress-track">
              <div className="progress-fill" style={{ width: `${uploadPct}%` }} />
            </div>
          </div>
        )}

        {selectedEntries.length > 0 && (
          <div
            style={{
              marginTop: 12,
              paddingTop: 12,
              borderTop: "1px solid var(--border-subtle)",
              display: "flex",
              alignItems: "center",
              justifyContent: "space-between",
              gap: 12,
              flexWrap: "wrap"
            }}
          >
            <span className="tabular" style={{ fontSize: 13, color: "var(--text-secondary)" }}>
              Выбрано: {selectedEntries.length}
            </span>
            <div className="toolbar-group">
              <button
                className="btn btn-sm"
                onClick={() => void api.downloadZip(selectedEntries.map((i) => i.path))}
              >
                <Archive size={14} /> Скачать ZIP
              </button>
              {canDelete && (
                <button
                  className="btn btn-sm btn-danger"
                  onClick={() => setModal({ type: "delete", items: selectedEntries })}
                >
                  <Trash2 size={14} /> Удалить выбранное
                </button>
              )}
              <button className="btn btn-sm" onClick={() => setSelected(new Set())}>
                Снять выбор
              </button>
            </div>
          </div>
        )}
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      <div className={`surface drop-target ${dragging ? "dragging" : ""}`}>
        {loading ? (
          <div className="empty-state">
            <p>Загрузка содержимого...</p>
          </div>
        ) : items.length === 0 ? (
          <div className="empty-state">
            <FolderPlus size={30} strokeWidth={1.5} />
            <h3>{search ? "Ничего не найдено" : "Эта папка пуста"}</h3>
            <p>
              {search
                ? "Попробуйте изменить запрос или очистить поиск."
                : "Перетащите файлы или папки прямо в это окно или нажмите «Загрузить»."}
            </p>
          </div>
        ) : viewMode === "list" ? (
          <div className="file-table-wrap">
            <table className="file-table">
              <thead>
                <tr>
                  <th style={{ width: 42 }}>
                    <button className="btn btn-icon btn-sm" onClick={toggleSelectAll} aria-label="Выбрать все">
                      {selected.size === items.length ? <CheckSquare size={15} /> : <Square size={15} />}
                    </button>
                  </th>
                  <th>Имя</th>
                  <th className="hide-sm">Размер</th>
                  <th className="hide-sm">Изменён</th>
                  <th style={{ textAlign: "right" }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {items.map((item) => {
                  const isSel = selected.has(item.path);
                  return (
                    <tr
                      key={item.path}
                      className={`file-row ${isSel ? "selected" : ""}`}
                      onDoubleClick={() => openEntry(item)}
                    >
                      <td onClick={(e) => e.stopPropagation()}>
                        <button
                          className="btn btn-icon btn-sm"
                          onClick={() => toggleSelect(item.path)}
                          aria-label={`Выбрать ${item.name}`}
                        >
                          {isSel ? <CheckSquare size={15} /> : <Square size={15} />}
                        </button>
                      </td>
                      <td onClick={() => openEntry(item)}>
                        <div className="file-name-cell">
                          <FileIcon category={item.category} />
                          <span className="file-name-text" title={item.path}>
                            {item.name}
                          </span>
                        </div>
                      </td>
                      <td className="hide-sm tabular" style={{ color: "var(--text-secondary)" }}>
                        {item.isDir ? "Папка" : formatBytes(item.size)}
                      </td>
                      <td className="hide-sm tabular" style={{ color: "var(--text-secondary)" }}>
                        {formatDate(item.modifiedAt)}
                      </td>
                      <td onClick={(e) => e.stopPropagation()}>
                        <div className="row-actions">
                          {!item.isDir && ["image", "video", "audio", "pdf", "text"].includes(item.category) && (
                            <button
                              className="btn btn-icon btn-sm"
                              onClick={() => openEntry(item)}
                              title="Просмотр"
                            >
                              <Eye size={14} />
                            </button>
                          )}
                          {!item.isDir ? (
                            <a
                              className="btn btn-icon btn-sm"
                              href={api.downloadUrl(item.path)}
                              title="Скачать"
                            >
                              <Download size={14} />
                            </a>
                          ) : (
                            <button
                              className="btn btn-icon btn-sm"
                              onClick={() => void api.downloadZip([item.path])}
                              title="Скачать как ZIP"
                            >
                              <Archive size={14} />
                            </button>
                          )}
                          <button
                            className="btn btn-icon btn-sm"
                            onClick={() =>
                              setModal({
                                type: "share",
                                item,
                                name: item.name,
                                password: "",
                                write: false,
                                days: "7"
                              })
                            }
                            title="Поделиться ссылкой"
                          >
                            <Share2 size={14} />
                          </button>
                          {canRename && (
                            <>
                              <button
                                className="btn btn-icon btn-sm"
                                onClick={() => setModal({ type: "rename", item, newName: item.name })}
                                title="Переименовать"
                              >
                                <Pencil size={14} />
                              </button>
                              <button
                                className="btn btn-icon btn-sm"
                                onClick={() =>
                                  setModal({
                                    type: "move",
                                    item,
                                    targetPath: item.path,
                                    isCopy: false
                                  })
                                }
                                title="Переместить / Копировать"
                              >
                                <Copy size={14} />
                              </button>
                            </>
                          )}
                          {canDelete && (
                            <button
                              className="btn btn-icon btn-sm btn-danger"
                              onClick={() => setModal({ type: "delete", items: [item] })}
                              title="Удалить"
                            >
                              <Trash2 size={14} />
                            </button>
                          )}
                        </div>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        ) : (
          <div className="file-grid">
            {items.map((item) => {
              const isSel = selected.has(item.path);
              return (
                <div
                  key={item.path}
                  className={`grid-item ${isSel ? "selected" : ""}`}
                  onClick={() => openEntry(item)}
                >
                  <div className="grid-item-top">
                    <FileIcon category={item.category} size={24} />
                    <button
                      className="btn btn-icon btn-sm"
                      onClick={(e) => {
                        e.stopPropagation();
                        toggleSelect(item.path);
                      }}
                    >
                      {isSel ? <CheckSquare size={15} /> : <Square size={15} />}
                    </button>
                  </div>
                  <div className="grid-item-name" title={item.name}>
                    {item.name}
                  </div>
                  <div className="grid-item-meta tabular">
                    {item.isDir ? "Папка" : formatBytes(item.size)}
                  </div>
                </div>
              );
            })}
          </div>
        )}
      </div>

      {/* Modals */}
      {modal && (
        <div className="modal-backdrop" onClick={() => setModal(null)}>
          <div
            className={`modal-box ${modal.type === "preview" ? "wide" : ""}`}
            onClick={(e) => e.stopPropagation()}
          >
            <div className="modal-head">
              <h3>
                {modal.type === "mkdir" && "Новая папка"}
                {modal.type === "rename" && "Переименовать"}
                {modal.type === "move" && (modal.isCopy ? "Копировать в путь" : "Переместить в путь")}
                {modal.type === "share" && `Поделиться: ${modal.item.name}`}
                {modal.type === "delete" && "Подтверждение удаления"}
                {modal.type === "preview" && modal.item.name}
              </h3>
              <button className="btn btn-icon btn-sm" onClick={() => setModal(null)}>
                <X size={16} />
              </button>
            </div>

            <div className="modal-body">
              {modal.type === "mkdir" && (
                <div className="field-group">
                  <label className="field-label">Название папки</label>
                  <input
                    className="input"
                    autoFocus
                    value={modal.name}
                    onChange={(e) => setModal({ ...modal, name: e.target.value })}
                    onKeyDown={(e) => e.key === "Enter" && void submitModal()}
                    placeholder="Например: Документы"
                  />
                </div>
              )}

              {modal.type === "rename" && (
                <div className="field-group">
                  <label className="field-label">Новое имя</label>
                  <input
                    className="input"
                    autoFocus
                    value={modal.newName}
                    onChange={(e) => setModal({ ...modal, newName: e.target.value })}
                    onKeyDown={(e) => e.key === "Enter" && void submitModal()}
                  />
                </div>
              )}

              {modal.type === "move" && (
                <>
                  <div className="toolbar-group">
                    <button
                      className={`btn btn-sm ${!modal.isCopy ? "btn-primary" : ""}`}
                      onClick={() => setModal({ ...modal, isCopy: false })}
                    >
                      Переместить
                    </button>
                    <button
                      className={`btn btn-sm ${modal.isCopy ? "btn-primary" : ""}`}
                      onClick={() => setModal({ ...modal, isCopy: true })}
                    >
                      Копировать
                    </button>
                  </div>
                  <div className="field-group">
                    <label className="field-label">Целевой путь в облаке</label>
                    <input
                      className="input mono"
                      autoFocus
                      value={modal.targetPath}
                      onChange={(e) => setModal({ ...modal, targetPath: e.target.value })}
                    />
                  </div>
                </>
              )}

              {modal.type === "share" && (
                <>
                  <div className="field-group">
                    <label className="field-label">Название ссылки</label>
                    <input
                      className="input"
                      value={modal.name}
                      onChange={(e) => setModal({ ...modal, name: e.target.value })}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Срок действия (дней, 0 — бессрочно)</label>
                    <input
                      className="input tabular"
                      type="number"
                      min={0}
                      value={modal.days}
                      onChange={(e) => setModal({ ...modal, days: e.target.value })}
                    />
                  </div>
                  <div className="field-group">
                    <label className="field-label">Пароль (необязательно)</label>
                    <input
                      className="input"
                      type="password"
                      value={modal.password}
                      onChange={(e) => setModal({ ...modal, password: e.target.value })}
                      placeholder="Оставьте пустым для доступа без пароля"
                    />
                  </div>
                  <label style={{ display: "flex", alignItems: "center", gap: 8, cursor: "pointer" }}>
                    <input
                      type="checkbox"
                      checked={modal.write}
                      onChange={(e) => setModal({ ...modal, write: e.target.checked })}
                    />
                    Разрешить загрузку файлов по ссылке
                  </label>
                </>
              )}

              {modal.type === "delete" && (
                <p style={{ margin: 0 }}>
                  Вы уверены, что хотите удалить выбранные объекты ({modal.items.length} шт.)? Это действие удалит их с диска сервера без корзины.
                </p>
              )}

              {modal.type === "preview" && (
                <>
                  {modal.item.category === "image" && (
                    <img
                      className="preview-media"
                      src={api.downloadUrl(modal.item.path, true)}
                      alt={modal.item.name}
                    />
                  )}
                  {modal.item.category === "video" && (
                    <video
                      className="preview-media"
                      controls
                      autoPlay
                      src={api.downloadUrl(modal.item.path, true)}
                    />
                  )}
                  {modal.item.category === "audio" && (
                    <audio controls style={{ width: "100%" }} src={api.downloadUrl(modal.item.path, true)} />
                  )}
                  {modal.item.category === "pdf" && (
                    <iframe
                      title={modal.item.name}
                      src={api.downloadUrl(modal.item.path, true)}
                      style={{ width: "100%", height: "68vh", border: "none", borderRadius: 8 }}
                    />
                  )}
                  {modal.item.category === "text" && (
                    <pre className="preview-text mono">
                      {modal.loadingText ? "Чтение файла..." : modal.textContent}
                    </pre>
                  )}
                </>
              )}
            </div>

            <div className="modal-foot">
              {modal.type === "preview" ? (
                <>
                  <a className="btn btn-primary" href={api.downloadUrl(modal.item.path)}>
                    <Download size={15} /> Скачать файл
                  </a>
                  <button className="btn" onClick={() => setModal(null)}>
                    Закрыть
                  </button>
                </>
              ) : (
                <>
                  <button className="btn" onClick={() => setModal(null)}>
                    Отмена
                  </button>
                  <button
                    className={`btn ${modal.type === "delete" ? "btn-danger" : "btn-primary"}`}
                    onClick={() => void submitModal()}
                  >
                    {modal.type === "delete"
                      ? "Удалить"
                      : modal.type === "share"
                      ? "Создать и скопировать"
                      : "Сохранить"}
                  </button>
                </>
              )}
            </div>
          </div>
        </div>
      )}
    </div>
  );
}
