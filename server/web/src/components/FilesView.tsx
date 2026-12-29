import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import {
  Archive,
  ArrowDown,
  ArrowLeft,
  ArrowRight,
  ArrowUp,
  ChevronRight,
  ClipboardPaste,
  Copy,
  Download,
  Eye,
  FolderInput,
  FolderPlus,
  Grid2x2,
  Home,
  List,
  MoreVertical,
  Pencil,
  RefreshCw,
  Scissors,
  Search,
  Share2,
  Trash2,
  Upload,
  X
} from "lucide-react";
import { api, formatBytes, formatDate } from "../api";
import type { FileEntryDto } from "../types";
import { FileIcon } from "./FileIcon";
import { ShareCreateModal } from "./ShareCreateModal";

interface FilesViewProps {
  canUpload: boolean;
  canDelete: boolean;
  canRename: boolean;
  notify: (msg: string) => void;
  onStorageChanged: () => void;
}

type SortField = "name" | "size" | "modifiedAt";
type SortDir = "asc" | "desc";

type ActiveModal =
  | { type: "mkdir"; name: string }
  | { type: "rename"; item: FileEntryDto; newName: string }
  | { type: "move"; items: FileEntryDto[]; targetDir: string; isCopy: boolean }
  | { type: "share"; item: FileEntryDto }
  | { type: "delete"; items: FileEntryDto[] }
  | { type: "preview"; item: FileEntryDto; textContent?: string; loadingText?: boolean }
  | null;

type ClipboardState = {
  mode: "copy" | "cut";
  items: FileEntryDto[];
} | null;

type ContextMenuState =
  | { kind: "item"; item: FileEntryDto; x: number; y: number }
  | { kind: "blank"; x: number; y: number }
  | null;

export function FilesView({
  canUpload,
  canDelete,
  canRename,
  notify,
  onStorageChanged
}: FilesViewProps) {
  const [currentPath, setCurrentPath] = useState("/");
  const [history, setHistory] = useState<string[]>(["/"]);
  const [historyIdx, setHistoryIdx] = useState(0);
  const [editingAddress, setEditingAddress] = useState(false);
  const [addressDraft, setAddressDraft] = useState("/");

  const [items, setItems] = useState<FileEntryDto[]>([]);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [search, setSearch] = useState("");
  const [viewMode, setViewMode] = useState<"list" | "grid">("list");
  const [sortField, setSortField] = useState<SortField>("name");
  const [sortDir, setSortDir] = useState<SortDir>("asc");

  const [selected, setSelected] = useState<Set<string>>(new Set());
  const [lastAnchorPath, setLastAnchorPath] = useState<string | null>(null);
  const [clipboard, setClipboard] = useState<ClipboardState>(null);

  const [dragging, setDragging] = useState(false);
  const internalDragRef = useRef<string[] | null>(null);
  const dragHoverRef = useRef<string | null>(null);
  const [dragHoverDir, setDragHoverDir] = useState<string | null>(null);
  const [uploadPct, setUploadPct] = useState<number | null>(null);
  const [zipPct, setZipPct] = useState<number | null>(null);
  const [modal, setModal] = useState<ActiveModal>(null);
  const [menuState, setMenuState] = useState<ContextMenuState>(null);

  const fileInputRef = useRef<HTMLInputElement>(null);
  const folderInputRef = useRef<HTMLInputElement>(null);

  const joinPath = useCallback(
    (dir: string, name: string) =>
      `${dir === "/" ? "" : dir.replace(/\/$/, "")}/${name.replace(/^\/+/, "")}`,
    []
  );

  const loadDir = useCallback(async (path: string, query?: string) => {
    setLoading(true);
    setError(null);
    try {
      const q = query?.trim();
      const res = await api.listFiles(path, q || undefined, Boolean(q));
      setCurrentPath(res.currentPath);
      setAddressDraft(res.currentPath);
      setItems(res.items);
      setSelected(new Set());
      setLastAnchorPath(null);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить содержимое папки.");
    } finally {
      setLoading(false);
    }
  }, []);

  useEffect(() => {
    const t = setTimeout(() => {
      void loadDir(currentPath, search);
    }, search ? 240 : 0);
    return () => clearTimeout(t);
  }, [currentPath, search, loadDir]);

  const sortedItems = useMemo(() => {
    const copy = [...items];
    copy.sort((a, b) => {
      if (a.isDir !== b.isDir) return a.isDir ? -1 : 1;
      let cmp = 0;
      if (sortField === "name") {
        cmp = a.name.localeCompare(b.name, "ru", { sensitivity: "base", numeric: true });
      } else if (sortField === "size") {
        cmp = (a.isDir ? 0 : a.size) - (b.isDir ? 0 : b.size);
      } else {
        cmp = new Date(a.modifiedAt).getTime() - new Date(b.modifiedAt).getTime();
      }
      return sortDir === "asc" ? cmp : -cmp;
    });
    return copy;
  }, [items, sortField, sortDir]);

  const selectedEntries = useMemo(
    () => sortedItems.filter((i) => selected.has(i.path)),
    [sortedItems, selected]
  );

  const selectedBytes = useMemo(
    () => selectedEntries.reduce((sum, i) => sum + (i.isDir ? 0 : i.size), 0),
    [selectedEntries]
  );

  const cutPathSet = useMemo(() => {
    if (clipboard?.mode !== "cut") return new Set<string>();
    return new Set(clipboard.items.map((i) => i.path));
  }, [clipboard]);

  const navigate = useCallback(
    (rawTarget: string, pushHistory = true) => {
      const clean = rawTarget.trim() || "/";
      const normalized = clean.startsWith("/") ? clean : `/${clean}`;
      setSearch("");
      setEditingAddress(false);
      setMenuState(null);
      if (pushHistory && normalized !== currentPath) {
        setHistory((prev) => [...prev.slice(0, historyIdx + 1), normalized]);
        setHistoryIdx((idx) => idx + 1);
      }
      setCurrentPath(normalized);
    },
    [currentPath, historyIdx]
  );

  const goBack = useCallback(() => {
    if (historyIdx <= 0) return;
    const nextIdx = historyIdx - 1;
    setHistoryIdx(nextIdx);
    setSearch("");
    setEditingAddress(false);
    setCurrentPath(history[nextIdx]);
  }, [history, historyIdx]);

  const goForward = useCallback(() => {
    if (historyIdx >= history.length - 1) return;
    const nextIdx = historyIdx + 1;
    setHistoryIdx(nextIdx);
    setSearch("");
    setEditingAddress(false);
    setCurrentPath(history[nextIdx]);
  }, [history, historyIdx]);

  const goUp = useCallback(() => {
    if (currentPath === "/") return;
    const parts = currentPath.split("/").filter(Boolean);
    const parent = parts.length <= 1 ? "/" : "/" + parts.slice(0, -1).join("/");
    navigate(parent);
  }, [currentPath, navigate]);

  const openEntry = useCallback(
    (item: FileEntryDto) => {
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
    },
    [navigate]
  );

  const handlePaste = useCallback(async () => {
    if (!clipboard || clipboard.items.length === 0) return;
    if (clipboard.mode === "cut" && !canRename) {
      notify("Нет прав на перемещение");
      return;
    }
    if (clipboard.mode === "copy" && !canUpload) {
      notify("Нет прав на копирование");
      return;
    }

    try {
      let movedOrCopied = 0;
      for (const it of clipboard.items) {
        const dest = joinPath(currentPath, it.name);
        if (clipboard.mode === "cut") {
          if (it.path === dest) continue;
          await api.rename(it.path, dest);
        } else {
          await api.copy(it.path, dest);
        }
        movedOrCopied++;
      }
      if (clipboard.mode === "cut") setClipboard(null);
      notify(
        clipboard.mode === "cut"
          ? `Перемещено объектов: ${movedOrCopied}`
          : `Скопировано объектов: ${movedOrCopied}`
      );
      await loadDir(currentPath, search);
      onStorageChanged();
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось вставить объекты");
    }
  }, [clipboard, canRename, canUpload, currentPath, joinPath, loadDir, notify, onStorageChanged, search]);

  useEffect(() => {
    const onOutside = () => setMenuState(null);
    window.addEventListener("click", onOutside);
    window.addEventListener("scroll", onOutside, true);
    return () => {
      window.removeEventListener("click", onOutside);
      window.removeEventListener("scroll", onOutside, true);
    };
  }, []);

  useEffect(() => {
    const isInputFocused = () => {
      const el = document.activeElement;
      if (!el) return false;
      const tag = el.tagName;
      return tag === "INPUT" || tag === "TEXTAREA" || tag === "SELECT" || (el as HTMLElement).isContentEditable;
    };

    const onKey = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        if (menuState) {
          setMenuState(null);
          return;
        }
        if (modal) {
          setModal(null);
          return;
        }
        if (editingAddress) {
          setEditingAddress(false);
          setAddressDraft(currentPath);
          return;
        }
        setSelected(new Set());
        return;
      }

      if (modal || isInputFocused()) return;

      if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a") {
        e.preventDefault();
        setSelected(new Set(sortedItems.map((i) => i.path)));
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "c" && selectedEntries.length > 0) {
        e.preventDefault();
        setClipboard({ mode: "copy", items: selectedEntries });
        notify(`Скопировано в буфер: ${selectedEntries.length}`);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "x" && selectedEntries.length > 0 && canRename) {
        e.preventDefault();
        setClipboard({ mode: "cut", items: selectedEntries });
        notify(`Вырезано в буфер: ${selectedEntries.length}`);
      } else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "v" && clipboard) {
        e.preventDefault();
        void handlePaste();
      } else if (e.key === "F2" && selectedEntries.length === 1 && canRename) {
        e.preventDefault();
        const it = selectedEntries[0];
        setModal({ type: "rename", item: it, newName: it.name });
      } else if (e.key === "Delete" && selectedEntries.length > 0 && canDelete) {
        e.preventDefault();
        setModal({ type: "delete", items: selectedEntries });
      } else if (e.key === "Enter" && selectedEntries.length === 1) {
        e.preventDefault();
        openEntry(selectedEntries[0]);
      } else if (e.key === "Backspace" && currentPath !== "/") {
        e.preventDefault();
        goUp();
      }
    };

    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [
    canDelete,
    canRename,
    clipboard,
    currentPath,
    editingAddress,
    goUp,
    handlePaste,
    menuState,
    modal,
    notify,
    openEntry,
    selectedEntries,
    sortedItems
  ]);

  const placeMenu = (x: number, y: number, approxH = 260, approxW = 210) => ({
    x: Math.min(Math.max(12, x), window.innerWidth - approxW - 12),
    y: Math.min(Math.max(12, y), window.innerHeight - approxH - 12)
  });

  const openItemButtonMenu = (e: React.MouseEvent, item: FileEntryDto) => {
    e.stopPropagation();
    const rect = (e.currentTarget as HTMLElement).getBoundingClientRect();
    const pos = placeMenu(rect.right - 200, rect.bottom + 4);
    setMenuState((prev) =>
      prev?.kind === "item" && prev.item.path === item.path ? null : { kind: "item", item, ...pos }
    );
  };

  const startZipDownload = useCallback(async (paths: string[]) => {
    if (paths.length === 0) return;
    setError(null);
    setZipPct(0);
    try {
      await api.downloadZip(paths, (pct) => setZipPct(pct));
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось сформировать ZIP-архив.");
    } finally {
      setZipPct(null);
    }
  }, []);

  const openContextMenu = (e: React.MouseEvent, item?: FileEntryDto) => {
    e.preventDefault();
    e.stopPropagation();
    if (item) {
      if (!selected.has(item.path)) {
        setSelected(new Set([item.path]));
        setLastAnchorPath(item.path);
      }
      const pos = placeMenu(e.clientX, e.clientY);
      setMenuState({ kind: "item", item, ...pos });
    } else {
      const pos = placeMenu(e.clientX, e.clientY, 160);
      setMenuState({ kind: "blank", ...pos });
    }
  };

  const handleRowClick = (e: React.MouseEvent, item: FileEntryDto) => {
    e.stopPropagation();
    setMenuState(null);
    if (e.shiftKey && lastAnchorPath) {
      const idxA = sortedItems.findIndex((x) => x.path === lastAnchorPath);
      const idxB = sortedItems.findIndex((x) => x.path === item.path);
      if (idxA >= 0 && idxB >= 0) {
        const [from, to] = idxA <= idxB ? [idxA, idxB] : [idxB, idxA];
        const next = new Set(e.ctrlKey || e.metaKey ? selected : []);
        for (let i = from; i <= to; i++) next.add(sortedItems[i].path);
        setSelected(next);
        return;
      }
    }
    if (e.ctrlKey || e.metaKey) {
      setSelected((prev) => {
        const next = new Set(prev);
        if (next.has(item.path)) next.delete(item.path);
        else next.add(item.path);
        return next;
      });
      setLastAnchorPath(item.path);
      return;
    }
    setSelected(new Set([item.path]));
    setLastAnchorPath(item.path);
  };

  const toggleCheckbox = (path: string) => {
    setSelected((prev) => {
      const next = new Set(prev);
      if (next.has(path)) next.delete(path);
      else next.add(path);
      return next;
    });
    setLastAnchorPath(path);
  };

  const toggleSelectAll = () => {
    if (selected.size === sortedItems.length && sortedItems.length > 0) {
      setSelected(new Set());
    } else {
      setSelected(new Set(sortedItems.map((i) => i.path)));
    }
  };

  const toggleSort = (field: SortField) => {
    if (sortField === field) {
      setSortDir((d) => (d === "asc" ? "desc" : "asc"));
    } else {
      setSortField(field);
      setSortDir("asc");
    }
  };

  const renderSortIcon = (field: SortField) => {
    if (sortField !== field) return null;
    return sortDir === "asc" ? <ArrowUp size={12} /> : <ArrowDown size={12} />;
  };

  const breadcrumbs = useMemo(() => {
    const parts = currentPath.split("/").filter(Boolean);
    return parts.map((name, i) => ({
      name,
      path: "/" + parts.slice(0, i + 1).join("/")
    }));
  }, [currentPath]);

  const handleUploadItems = async (entries: Array<{ file: File; relativePath?: string }>, destDir = currentPath) => {
    if (entries.length === 0) return;
    setUploadPct(0);
    try {
      await api.uploadFiles(destDir, entries, setUploadPct);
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

  const setHoverDirSafe = useCallback((dir: string | null) => {
    if (dragHoverRef.current === dir) return;
    dragHoverRef.current = dir;
    setDragHoverDir(dir);
  }, []);

  const isInternalMove = (ev: React.DragEvent) =>
    internalDragRef.current !== null || Array.from(ev.dataTransfer.types ?? []).includes("application/x-auracloud-move");

  const startInternalDrag = (ev: React.DragEvent, item: FileEntryDto) => {
    if (!canRename) {
      ev.preventDefault();
      return;
    }
    const pathsToDrag = selected.has(item.path) && selected.size > 0
      ? selectedEntries.map((x) => x.path)
      : [item.path];
    internalDragRef.current = pathsToDrag;
    ev.dataTransfer.effectAllowed = "move";
    ev.dataTransfer.setData("application/x-auracloud-move", JSON.stringify(pathsToDrag));
    ev.dataTransfer.setData("text/plain", pathsToDrag.join("\n"));
  };

  const canDropIntoDir = (targetDir: string, paths: string[] | null): boolean => {
    if (!canRename) return false;
    const normTarget = targetDir.replace(/\/+$/, "") || "/";
    if (normTarget === currentPath.replace(/\/+$/, "") || (normTarget === "/" && currentPath === "/")) {
      return false;
    }
    if (!paths || paths.length === 0) return true;
    return paths.every((src) => {
      const cleanSrc = src.replace(/\/+$/, "");
      return cleanSrc !== normTarget && !normTarget.startsWith(cleanSrc + "/");
    });
  };

  const handleFolderDrop = async (ev: React.DragEvent, targetDir: string) => {
    ev.preventDefault();
    ev.stopPropagation();
    setHoverDirSafe(null);
    setDragging(false);

    if (isInternalMove(ev)) {
      let paths = internalDragRef.current;
      if (!paths) {
        try {
          const raw = ev.dataTransfer.getData("application/x-auracloud-move");
          if (raw) paths = JSON.parse(raw) as string[];
        } catch {}
      }
      internalDragRef.current = null;
      if (!canDropIntoDir(targetDir, paths)) return;
      try {
        let moved = 0;
        for (const src of paths!) {
          const name = src.split("/").filter(Boolean).pop();
          if (!name) continue;
          await api.rename(src, joinPath(targetDir, name));
          moved++;
        }
        if (moved > 0) {
          notify(`Перемещено объектов: ${moved}`);
          await loadDir(currentPath, search);
          onStorageChanged();
        }
      } catch (e) {
        notify(e instanceof Error ? e.message : "Не удалось переместить файлы");
      }
      return;
    }

    if (!canUpload) return;
    const collected = await collectDroppedFiles(ev);
    if (collected.length > 0) {
      await handleUploadItems(collected, targetDir);
    }
  };

  const collectDroppedFiles = async (ev: React.DragEvent) => {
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
    return collected;
  };

  const onDrop = async (ev: React.DragEvent) => {
    ev.preventDefault();
    setDragging(false);
    setHoverDirSafe(null);
    if (isInternalMove(ev)) {
      internalDragRef.current = null;
      return;
    }
    if (!canUpload) return;

    const collected = await collectDroppedFiles(ev);
    await handleUploadItems(collected);
  };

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
        const targetDir = modal.targetDir.trim() || "/";
        for (const it of modal.items) {
          const dest = joinPath(targetDir, it.name);
          if (modal.isCopy) {
            await api.copy(it.path, dest);
          } else {
            await api.rename(it.path, dest);
          }
        }
        notify(modal.isCopy ? `Скопировано объектов: ${modal.items.length}` : `Перемещено объектов: ${modal.items.length}`);
        setModal(null);
        await loadDir(currentPath, search);
        onStorageChanged();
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

  const activeItemsForActions = selectedEntries;

  return (
    <div
      className="content-inner user-select-none"
      onClick={() => {
        setMenuState(null);
      }}
      onDragOver={(e) => {
        if (isInternalMove(e)) return;
        e.preventDefault();
        if (canUpload) setDragging(true);
      }}
      onDragLeave={(e) => {
        if (e.currentTarget === e.target) {
          setDragging(false);
          setHoverDirSafe(null);
        }
      }}
      onDragEnd={() => {
        internalDragRef.current = null;
        setHoverDirSafe(null);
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
          {/* Navigation + Windows-style Address Bar */}
          <div className="explorer-nav-row">
            <div className="explorer-nav-btns">
              <button
                className="btn btn-icon btn-sm"
                disabled={historyIdx <= 0}
                onClick={goBack}
                title="Назад"
                aria-label="Назад"
              >
                <ArrowLeft size={15} />
              </button>
              <button
                className="btn btn-icon btn-sm"
                disabled={historyIdx >= history.length - 1}
                onClick={goForward}
                title="Вперёд"
                aria-label="Вперёд"
              >
                <ArrowRight size={15} />
              </button>
              <button
                className="btn btn-icon btn-sm"
                disabled={currentPath === "/"}
                onClick={goUp}
                title="Вверх (Backspace)"
                aria-label="На уровень вверх"
              >
                <ArrowUp size={15} />
              </button>
            </div>

            <div className="address-bar">
              {editingAddress ? (
                <input
                  className="mono"
                  autoFocus
                  style={{
                    width: "100%",
                    border: "none",
                    background: "transparent",
                    outline: "none",
                    fontSize: 13,
                    padding: "4px 6px"
                  }}
                  value={addressDraft}
                  onChange={(e) => setAddressDraft(e.target.value)}
                  onBlur={() => setEditingAddress(false)}
                  onKeyDown={(e) => {
                    if (e.key === "Enter") navigate(addressDraft);
                    if (e.key === "Escape") {
                      setEditingAddress(false);
                      setAddressDraft(currentPath);
                    }
                  }}
                />
              ) : (
                <>
                  <nav className="breadcrumbs" aria-label="Путь к папке">
                    <button
                      className={`crumb-btn ${currentPath === "/" ? "current" : ""} ${dragHoverDir === "/" ? "drop-folder-hover" : ""}`}
                      onClick={() => navigate("/")}
                      onDragOver={(e) => {
                        const isInt = isInternalMove(e);
                        if ((isInt && canDropIntoDir("/", internalDragRef.current)) || (!isInt && canUpload && Array.from(e.dataTransfer.types ?? []).includes("Files"))) {
                          e.preventDefault();
                          e.stopPropagation();
                          e.dataTransfer.dropEffect = isInt ? "move" : "copy";
                          setHoverDirSafe("/");
                        }
                      }}
                      onDragLeave={(e) => {
                        if (!e.currentTarget.contains(e.relatedTarget as Node)) setHoverDirSafe(dragHoverRef.current === "/" ? null : dragHoverRef.current);
                      }}
                      onDrop={(e) => void handleFolderDrop(e, "/")}
                    >
                      <Home size={14} /> Корень
                    </button>
                    {breadcrumbs.map((b, idx) => (
                      <span
                        key={b.path}
                        style={{ display: "inline-flex", alignItems: "center", gap: 2, minWidth: 0, maxWidth: "100%" }}
                      >
                        <ChevronRight size={14} style={{ color: "var(--text-muted)", flexShrink: 0 }} />
                        <button
                          className={`crumb-btn ${idx === breadcrumbs.length - 1 ? "current" : ""} ${dragHoverDir === b.path ? "drop-folder-hover" : ""}`}
                          onClick={() => navigate(b.path)}
                          onDragOver={(e) => {
                            const isInt = isInternalMove(e);
                            if ((isInt && canDropIntoDir(b.path, internalDragRef.current)) || (!isInt && canUpload && Array.from(e.dataTransfer.types ?? []).includes("Files"))) {
                              e.preventDefault();
                              e.stopPropagation();
                              e.dataTransfer.dropEffect = isInt ? "move" : "copy";
                              setHoverDirSafe(b.path);
                            }
                          }}
                          onDragLeave={(e) => {
                            if (!e.currentTarget.contains(e.relatedTarget as Node)) setHoverDirSafe(dragHoverRef.current === b.path ? null : dragHoverRef.current);
                          }}
                          onDrop={(e) => void handleFolderDrop(e, b.path)}
                          title={b.name}
                        >
                          <span className="crumb-text">{b.name}</span>
                        </button>
                      </span>
                    ))}
                  </nav>
                  <button
                    className="btn btn-icon btn-sm"
                    style={{ height: 28, width: 28, border: "none", background: "transparent" }}
                    onClick={() => {
                      setAddressDraft(currentPath);
                      setEditingAddress(true);
                    }}
                    title="Ввести путь вручную"
                    aria-label="Редактировать путь"
                  >
                    <Pencil size={13} />
                  </button>
                </>
              )}
            </div>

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
          </div>

          {/* Windows-style Command Bar */}
          <div className="explorer-cmd-row">
            <div className="toolbar-group">
              {canUpload && (
                <>
                  <button className="btn btn-primary btn-sm" onClick={() => fileInputRef.current?.click()}>
                    <Upload size={14} /> Загрузить
                  </button>
                  <button className="btn btn-sm hide-sm" onClick={() => folderInputRef.current?.click()}>
                    <FolderInput size={14} /> Папку
                  </button>
                  <button className="btn btn-sm" onClick={() => setModal({ type: "mkdir", name: "" })}>
                    <FolderPlus size={14} /> Новая папка
                  </button>
                </>
              )}

              {activeItemsForActions.length > 0 && (
                <>
                  <button
                    className="btn btn-sm"
                    onClick={() => {
                      setClipboard({ mode: "copy", items: activeItemsForActions });
                      notify(`Скопировано в буфер: ${activeItemsForActions.length}`);
                    }}
                    title="Копировать (Ctrl+C)"
                  >
                    <Copy size={14} /> <span className="hide-sm">Копировать</span>
                  </button>
                  {canRename && (
                    <button
                      className="btn btn-sm"
                      onClick={() => {
                        setClipboard({ mode: "cut", items: activeItemsForActions });
                        notify(`Вырезано в буфер: ${activeItemsForActions.length}`);
                      }}
                      title="Вырезать (Ctrl+X)"
                    >
                      <Scissors size={14} /> <span className="hide-sm">Вырезать</span>
                    </button>
                  )}
                  {activeItemsForActions.length === 1 && canRename && (
                    <button
                      className="btn btn-sm"
                      onClick={() => setModal({ type: "rename", item: activeItemsForActions[0], newName: activeItemsForActions[0].name })}
                      title="Переименовать (F2)"
                    >
                      <Pencil size={14} /> <span className="hide-sm">Переименовать</span>
                    </button>
                  )}
                  <button
                    className="btn btn-sm"
                    onClick={() => {
                      if (activeItemsForActions.length === 1 && !activeItemsForActions[0].isDir) {
                        window.location.href = api.downloadUrl(activeItemsForActions[0].path);
                      } else {
                        void startZipDownload(activeItemsForActions.map((i) => i.path));
                      }
                    }}
                    title="Скачать"
                  >
                    <Download size={14} /> <span className="hide-sm">Скачать</span>
                  </button>
                  {canDelete && (
                    <button
                      className="btn btn-sm btn-danger"
                      onClick={() => setModal({ type: "delete", items: activeItemsForActions })}
                      title="Удалить (Delete)"
                    >
                      <Trash2 size={14} /> <span className="hide-sm">Удалить</span>
                    </button>
                  )}
                </>
              )}

              {clipboard && clipboard.items.length > 0 && (
                <button
                  className="btn btn-sm"
                  onClick={() => void handlePaste()}
                  title={`Вставить сюда (${clipboard.items.length}) · Ctrl+V`}
                >
                  <ClipboardPaste size={14} /> Вставить ({clipboard.items.length})
                </button>
              )}
            </div>

            <div className="toolbar-group">
              <button
                className="btn btn-icon btn-sm"
                onClick={() => setViewMode((v) => (v === "list" ? "grid" : "list"))}
                title={viewMode === "list" ? "Крупные значки (плитка)" : "Таблица (список)"}
                aria-label="Переключить вид"
              >
                {viewMode === "list" ? <Grid2x2 size={15} /> : <List size={15} />}
              </button>
              <button
                className="btn btn-icon btn-sm"
                onClick={() => void loadDir(currentPath, search)}
                title="Обновить"
                aria-label="Обновить"
              >
                <RefreshCw size={14} />
              </button>
            </div>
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

        {zipPct !== null && (
          <div style={{ marginTop: 12, display: "flex", flexDirection: "column", gap: 6 }}>
            <div className="quota-row">
              <span>Подготовка архива для скачивания...</span>
              <span className="tabular">{zipPct}%</span>
            </div>
            <div className="progress-track">
              <div className="progress-fill" style={{ width: `${zipPct}%` }} />
            </div>
          </div>
        )}
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      <div
        className={`surface drop-target ${dragging ? "dragging" : ""}`}
        onClick={() => setSelected(new Set())}
        onContextMenu={(e) => openContextMenu(e)}
      >
        {loading ? (
          <div className="empty-state">
            <p>Загрузка содержимого...</p>
          </div>
        ) : sortedItems.length === 0 ? (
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
                  <th style={{ width: 40, textAlign: "center", paddingLeft: 14, paddingRight: 6 }}>
                    <input
                      type="checkbox"
                      className="file-check"
                      checked={selected.size === sortedItems.length && sortedItems.length > 0}
                      onChange={() => toggleSelectAll()}
                      aria-label="Выбрать все"
                    />
                  </th>
                  <th style={{ width: "100%" }}>
                    <button className="sort-btn" onClick={() => toggleSort("name")}>
                      Имя {renderSortIcon("name")}
                    </button>
                  </th>
                  <th className="hide-sm nowrap">
                    <button className="sort-btn" onClick={() => toggleSort("size")}>
                      Размер {renderSortIcon("size")}
                    </button>
                  </th>
                  <th className="hide-md nowrap">
                    <button className="sort-btn" onClick={() => toggleSort("modifiedAt")}>
                      Изменён {renderSortIcon("modifiedAt")}
                    </button>
                  </th>
                  <th style={{ textAlign: "right", width: 1 }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {sortedItems.map((item) => {
                  const isSel = selected.has(item.path);
                  const isCut = cutPathSet.has(item.path);
                  const isDropTarget = item.isDir && dragHoverDir === item.path;
                  return (
                    <tr
                      key={item.path}
                      className={`file-row ${isSel ? "selected" : ""} ${isCut ? "cut" : ""} ${isDropTarget ? "drop-folder-hover" : ""}`}
                      draggable={canRename}
                      onDragStart={(e) => startInternalDrag(e, item)}
                      onDragOver={(e) => {
                        if (!item.isDir) return;
                        const isInt = isInternalMove(e);
                        if ((isInt && canDropIntoDir(item.path, internalDragRef.current)) || (!isInt && canUpload && Array.from(e.dataTransfer.types ?? []).includes("Files"))) {
                          e.preventDefault();
                          e.stopPropagation();
                          e.dataTransfer.dropEffect = isInt ? "move" : "copy";
                          setHoverDirSafe(item.path);
                        }
                      }}
                      onDragLeave={(e) => {
                        if (item.isDir && !e.currentTarget.contains(e.relatedTarget as Node)) {
                          setHoverDirSafe(dragHoverRef.current === item.path ? null : dragHoverRef.current);
                        }
                      }}
                      onDrop={(e) => {
                        if (item.isDir) void handleFolderDrop(e, item.path);
                      }}
                      onClick={(e) => handleRowClick(e, item)}
                      onDoubleClick={() => openEntry(item)}
                      onContextMenu={(e) => openContextMenu(e, item)}
                    >
                      <td style={{ textAlign: "center", paddingLeft: 14, paddingRight: 6 }} onClick={(e) => e.stopPropagation()}>
                        <input
                          type="checkbox"
                          className="file-check"
                          checked={isSel}
                          onChange={() => toggleCheckbox(item.path)}
                          aria-label={`Выбрать ${item.name}`}
                        />
                      </td>
                      <td style={{ width: "100%", maxWidth: 0 }}>
                        <div className="file-name-cell">
                          <FileIcon category={item.category} />
                          <span className="file-name-text" title={`${item.name} — двойной клик для открытия`}>
                            {item.name}
                          </span>
                        </div>
                      </td>
                      <td className="hide-sm tabular nowrap" style={{ color: "var(--text-secondary)" }}>
                        {item.isDir ? "Папка" : formatBytes(item.size)}
                      </td>
                      <td className="hide-md tabular nowrap" style={{ color: "var(--text-secondary)" }}>
                        {formatDate(item.modifiedAt)}
                      </td>
                      <td onClick={(e) => e.stopPropagation()}>
                        <div className="row-actions">
                          {!item.isDir ? (
                            <a
                              className="btn btn-icon btn-sm hide-sm"
                              draggable={false}
                              href={api.downloadUrl(item.path)}
                              title="Скачать"
                              aria-label={`Скачать ${item.name}`}
                            >
                              <Download size={14} />
                            </a>
                          ) : (
                            <button
                              className="btn btn-icon btn-sm hide-sm"
                              onClick={() => void startZipDownload([item.path])}
                              title="Скачать как ZIP"
                              aria-label={`Скачать ${item.name} как ZIP`}
                            >
                              <Archive size={14} />
                            </button>
                          )}
                          <button
                            className="btn btn-icon btn-sm"
                            onClick={(e) => openItemButtonMenu(e, item)}
                            title="Действия"
                            aria-label={`Действия для ${item.name}`}
                            aria-expanded={menuState?.kind === "item" && menuState.item.path === item.path}
                          >
                            <MoreVertical size={14} />
                          </button>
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
            {sortedItems.map((item) => {
              const isSel = selected.has(item.path);
              const isCut = cutPathSet.has(item.path);
              const isDropTarget = item.isDir && dragHoverDir === item.path;
              return (
                <div
                  key={item.path}
                  className={`grid-item ${isSel ? "selected" : ""} ${isCut ? "cut" : ""} ${isDropTarget ? "drop-folder-hover" : ""}`}
                  draggable={canRename}
                  onDragStart={(e) => startInternalDrag(e, item)}
                  onDragOver={(e) => {
                    if (!item.isDir) return;
                    const isInt = isInternalMove(e);
                    if ((isInt && canDropIntoDir(item.path, internalDragRef.current)) || (!isInt && canUpload && Array.from(e.dataTransfer.types ?? []).includes("Files"))) {
                      e.preventDefault();
                      e.stopPropagation();
                      e.dataTransfer.dropEffect = isInt ? "move" : "copy";
                      setHoverDirSafe(item.path);
                    }
                  }}
                  onDragLeave={(e) => {
                    if (item.isDir && !e.currentTarget.contains(e.relatedTarget as Node)) {
                      setHoverDirSafe(dragHoverRef.current === item.path ? null : dragHoverRef.current);
                    }
                  }}
                  onDrop={(e) => {
                    if (item.isDir) void handleFolderDrop(e, item.path);
                  }}
                  onClick={(e) => handleRowClick(e, item)}
                  onDoubleClick={() => openEntry(item)}
                  onContextMenu={(e) => openContextMenu(e, item)}
                >
                  <div className="grid-item-top">
                    <FileIcon category={item.category} size={24} />
                    <div style={{ display: "flex", alignItems: "center", gap: 6 }}>
                      <input
                        type="checkbox"
                        className="file-check"
                        checked={isSel}
                        onClick={(e) => e.stopPropagation()}
                        onChange={() => toggleCheckbox(item.path)}
                        aria-label={`Выбрать ${item.name}`}
                      />
                      <button
                        className="btn btn-icon btn-sm"
                        onClick={(e) => openItemButtonMenu(e, item)}
                        title="Действия"
                        aria-label={`Действия для ${item.name}`}
                      >
                        <MoreVertical size={14} />
                      </button>
                    </div>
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

        {/* Windows Explorer Status Bar */}
        {!loading && (
          <div className="explorer-statusbar tabular">
            <span>
              Элементов: {sortedItems.length}
              {selectedEntries.length > 0 &&
                ` · Выбрано: ${selectedEntries.length}${selectedBytes > 0 ? ` (${formatBytes(selectedBytes)})` : ""}`}
            </span>
            <span className="hide-sm" style={{ color: "var(--text-muted)" }}>
              Клик — выбрать · Двойной клик — открыть · ПКМ — меню
            </span>
          </div>
        )}
      </div>

      {/* Floating Context Menu */}
      {menuState && (
        <div
          className="action-menu"
          style={{ position: "fixed", top: menuState.y, left: menuState.x, right: "auto", zIndex: 70 }}
          onClick={(e) => e.stopPropagation()}
        >
          {menuState.kind === "blank" ? (
            <>
              {clipboard && (
                <button
                  className="action-menu-item"
                  onClick={() => {
                    setMenuState(null);
                    void handlePaste();
                  }}
                >
                  <ClipboardPaste size={14} /> Вставить ({clipboard.items.length})
                </button>
              )}
              {canUpload && (
                <button
                  className="action-menu-item"
                  onClick={() => {
                    setMenuState(null);
                    setModal({ type: "mkdir", name: "" });
                  }}
                >
                  <FolderPlus size={14} /> Новая папка
                </button>
              )}
              <button
                className="action-menu-item"
                onClick={() => {
                  setMenuState(null);
                  void loadDir(currentPath, search);
                }}
              >
                <RefreshCw size={14} /> Обновить
              </button>
            </>
          ) : (
            <>
              {(menuState.item.isDir ||
                ["image", "video", "audio", "pdf", "text"].includes(menuState.item.category)) && (
                <button
                  className="action-menu-item"
                  onClick={() => {
                    const it = menuState.item;
                    setMenuState(null);
                    openEntry(it);
                  }}
                >
                  <Eye size={14} /> Открыть
                </button>
              )}
              {!menuState.item.isDir ? (
                <a
                  className="action-menu-item"
                  href={api.downloadUrl(menuState.item.path)}
                  onClick={() => setMenuState(null)}
                >
                  <Download size={14} /> Скачать
                </a>
              ) : (
                <button
                  className="action-menu-item"
                  onClick={() => {
                    const it = menuState.item;
                    setMenuState(null);
                    void startZipDownload([it.path]);
                  }}
                >
                  <Archive size={14} /> Скачать ZIP
                </button>
              )}
              <button
                className="action-menu-item"
                onClick={() => {
                  const it = menuState.item;
                  setMenuState(null);
                  setModal({ type: "share", item: it });
                }}
              >
                <Share2 size={14} /> Поделиться ссылкой
              </button>
              <button
                className="action-menu-item"
                onClick={() => {
                  const list = selectedEntries.length > 1 && selected.has(menuState.item.path) ? selectedEntries : [menuState.item];
                  setMenuState(null);
                  setClipboard({ mode: "copy", items: list });
                  notify(`Скопировано в буфер: ${list.length}`);
                }}
              >
                <Copy size={14} /> Копировать
              </button>
              {canRename && (
                <>
                  <button
                    className="action-menu-item"
                    onClick={() => {
                      const list = selectedEntries.length > 1 && selected.has(menuState.item.path) ? selectedEntries : [menuState.item];
                      setMenuState(null);
                      setClipboard({ mode: "cut", items: list });
                      notify(`Вырезано в буфер: ${list.length}`);
                    }}
                  >
                    <Scissors size={14} /> Вырезать
                  </button>
                  <button
                    className="action-menu-item"
                    onClick={() => {
                      const it = menuState.item;
                      setMenuState(null);
                      setModal({ type: "rename", item: it, newName: it.name });
                    }}
                  >
                    <Pencil size={14} /> Переименовать
                  </button>
                  <button
                    className="action-menu-item"
                    onClick={() => {
                      const list = selectedEntries.length > 1 && selected.has(menuState.item.path) ? selectedEntries : [menuState.item];
                      setMenuState(null);
                      setModal({ type: "move", items: list, targetDir: currentPath, isCopy: false });
                    }}
                  >
                    <FolderInput size={14} /> Переместить в папку…
                  </button>
                </>
              )}
              {canDelete && (
                <button
                  className="action-menu-item danger"
                  onClick={() => {
                    const list = selectedEntries.length > 1 && selected.has(menuState.item.path) ? selectedEntries : [menuState.item];
                    setMenuState(null);
                    setModal({ type: "delete", items: list });
                  }}
                >
                  <Trash2 size={14} /> Удалить
                </button>
              )}
            </>
          )}
        </div>
      )}

      {modal?.type === "share" && (
        <ShareCreateModal
          initialPath={modal.item.path}
          initialName={modal.item.name}
          notify={notify}
          onCreated={() => {}}
          onClose={() => setModal(null)}
        />
      )}

      {modal && modal.type !== "share" && (
        <div className="modal-backdrop" onClick={() => setModal(null)}>
          <div
            className={`modal-box ${modal.type === "preview" ? "wide" : ""}`}
            role="dialog"
            aria-modal="true"
            onClick={(e) => e.stopPropagation()}
          >
            <div className="modal-head">
              <h3>
                {modal.type === "mkdir" && "Новая папка"}
                {modal.type === "rename" && "Переименовать"}
                {modal.type === "move" && (modal.isCopy ? "Копировать в папку" : "Переместить в папку")}
                {modal.type === "delete" && "Подтверждение удаления"}
                {modal.type === "preview" && modal.item.name}
              </h3>
              <button className="btn btn-icon btn-sm" onClick={() => setModal(null)} aria-label="Закрыть">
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
                    <label className="field-label">Целевая папка в облаке (выбрано: {modal.items.length})</label>
                    <input
                      className="input mono"
                      autoFocus
                      value={modal.targetDir}
                      onChange={(e) => setModal({ ...modal, targetDir: e.target.value })}
                      onKeyDown={(e) => e.key === "Enter" && void submitModal()}
                      placeholder="/"
                    />
                  </div>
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
                    {modal.type === "delete" ? "Удалить" : "Сохранить"}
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
