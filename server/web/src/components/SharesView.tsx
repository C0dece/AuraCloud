import { useEffect, useState } from "react";
import { Copy, ExternalLink, Link2, Plus, RefreshCw, Trash2 } from "lucide-react";
import { api, formatDate } from "../api";
import type { ShareDto } from "../types";
import { ShareCreateModal } from "./ShareCreateModal";

export function SharesView({ notify }: { notify: (msg: string) => void }) {
  const [shares, setShares] = useState<ShareDto[]>([]);
  const [baseUrl, setBaseUrl] = useState("");
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);
  const [creating, setCreating] = useState(false);

  const load = async () => {
    setLoading(true);
    setError(null);
    try {
      const res = await api.listShares();
      setBaseUrl(res.publicBaseUrl.replace(/\/$/, ""));
      setShares(Array.isArray(res.shares) ? res.shares : []);
    } catch (e) {
      setError(e instanceof Error ? e.message : "Не удалось загрузить список ссылок.");
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void load();
  }, []);

  const copyLink = async (id: string) => {
    const url = `${baseUrl || window.location.origin}/web/shares/${id}`;
    await navigator.clipboard.writeText(url);
    notify("Ссылка скопирована в буфер обмена");
  };

  const revoke = async (id: string) => {
    try {
      await api.deleteShare(id);
      setShares((prev) => prev.filter((s) => s.id !== id));
      notify("Общая ссылка отозвана");
    } catch (e) {
      notify(e instanceof Error ? e.message : "Не удалось удалить ссылку");
    }
  };

  return (
    <div className="content-inner">
      <div className="surface surface-pad">
        <div className="section-head">
          <div>
            <h2 className="section-title">Общие ссылки</h2>
            <p className="section-sub">
              Публичные ссылки на файлы и папки с ограничением по сроку, паролю и правам загрузки.
            </p>
          </div>
          <div className="toolbar-group">
            <button className="btn" onClick={() => void load()} disabled={loading}>
              <RefreshCw size={15} /> Обновить
            </button>
            <button className="btn btn-primary" onClick={() => setCreating(true)}>
              <Plus size={15} /> Создать ссылку
            </button>
          </div>
        </div>
      </div>

      {error && <div className="alert alert-danger">{error}</div>}

      <div className="surface">
        {loading ? (
          <div className="empty-state">
            <p>Загрузка ссылок...</p>
          </div>
        ) : shares.length === 0 ? (
          <div className="empty-state">
            <Link2 size={28} strokeWidth={1.5} />
            <h3>Активных ссылок пока нет</h3>
            <p>Нажмите «Создать ссылку» или выберите «Поделиться» в контекстном меню нужного файла в «Мои файлы».</p>
          </div>
        ) : (
          <div className="file-table-wrap">
            <table className="file-table responsive-cards">
              <thead>
                <tr>
                  <th>Название</th>
                  <th>Пути</th>
                  <th className="nowrap">Доступ</th>
                  <th className="nowrap">Переходы</th>
                  <th className="nowrap">Срок</th>
                  <th style={{ textAlign: "right" }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {shares.map((s) => {
                  const fullUrl = `${baseUrl || window.location.origin}/web/shares/${s.id}`;
                  const expLabel =
                    !s.expires_at || s.expires_at === 0
                      ? "Бессрочно"
                      : formatDate(new Date(s.expires_at).toISOString());
                  return (
                    <tr key={s.id}>
                      <td data-label="Название">
                        <div style={{ display: "flex", alignItems: "center", gap: 8, flexWrap: "wrap" }}>
                          <span style={{ fontWeight: 500 }}>{s.name || s.id}</span>
                          {s.has_password && (
                            <span className="pill pill-accent">С паролем</span>
                          )}
                        </div>
                      </td>
                      <td data-label="Пути" className="mono path-break" style={{ fontSize: 12 }}>
                        {(s.paths ?? []).join(", ")}
                      </td>
                      <td data-label="Доступ" className="nowrap">
                        {(s.scope ?? []).includes("write") ? "Чтение и загрузка" : "Только чтение"}
                      </td>
                      <td data-label="Переходы" className="tabular nowrap">
                        {s.used_tokens ?? 0}
                        {s.max_tokens ? ` / ${s.max_tokens}` : ""}
                      </td>
                      <td data-label="Срок" className="tabular nowrap" style={{ color: "var(--text-secondary)" }}>
                        {expLabel}
                      </td>
                      <td>
                        <div className="row-actions">
                          <button className="btn btn-sm" onClick={() => void copyLink(s.id)} title="Копировать ссылку">
                            <Copy size={14} /> Копировать
                          </button>
                          <a className="btn btn-icon btn-sm" href={fullUrl} target="_blank" rel="noreferrer" title="Открыть" aria-label="Открыть ссылку">
                            <ExternalLink size={14} />
                          </a>
                          <button className="btn btn-icon btn-sm btn-danger" onClick={() => void revoke(s.id)} title="Отозвать" aria-label="Отозвать ссылку">
                            <Trash2 size={14} />
                          </button>
                        </div>
                      </td>
                    </tr>
                  );
                })}
              </tbody>
            </table>
          </div>
        )}
      </div>

      {creating && (
        <ShareCreateModal
          initialPath="/"
          allowEditPath
          notify={notify}
          onCreated={() => void load()}
          onClose={() => setCreating(false)}
        />
      )}
    </div>
  );
}
