import { useEffect, useState } from "react";
import { Copy, ExternalLink, Link2, RefreshCw, Trash2 } from "lucide-react";
import { api } from "../api";
import type { ShareDto } from "../types";

export function SharesView({ notify }: { notify: (msg: string) => void }) {
  const [shares, setShares] = useState<ShareDto[]>([]);
  const [baseUrl, setBaseUrl] = useState("");
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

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
              Создать новую ссылку можно из контекста любого файла или папки в разделе «Мои файлы».
            </p>
          </div>
          <button className="btn" onClick={() => void load()} disabled={loading}>
            <RefreshCw size={15} /> Обновить
          </button>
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
            <p>Нажмите «Поделиться» на нужном файле или папке в проводнике, чтобы выдать временный или постоянный доступ.</p>
          </div>
        ) : (
          <div className="file-table-wrap">
            <table className="file-table">
              <thead>
                <tr>
                  <th>Название</th>
                  <th>Пути</th>
                  <th className="hide-sm">Доступ</th>
                  <th className="hide-sm">Переходы</th>
                  <th style={{ textAlign: "right" }}>Действия</th>
                </tr>
              </thead>
              <tbody>
                {shares.map((s) => {
                  const fullUrl = `${baseUrl || window.location.origin}/web/shares/${s.id}`;
                  return (
                    <tr key={s.id}>
                      <td>
                        <div style={{ fontWeight: 500 }}>{s.name || s.id}</div>
                        {s.has_password && (
                          <span className="pill pill-accent" style={{ marginTop: 4 }}>
                            С паролем
                          </span>
                        )}
                      </td>
                      <td className="mono" style={{ fontSize: 12 }}>
                        {(s.paths ?? []).join(", ")}
                      </td>
                      <td className="hide-sm">
                        {(s.scope ?? []).includes("write") ? "Чтение и загрузка" : "Только чтение"}
                      </td>
                      <td className="hide-sm tabular">
                        {s.used_tokens ?? 0}
                        {s.max_tokens ? ` / ${s.max_tokens}` : ""}
                      </td>
                      <td>
                        <div className="row-actions">
                          <button className="btn btn-sm" onClick={() => void copyLink(s.id)} title="Копировать ссылку">
                            <Copy size={14} /> Копировать
                          </button>
                          <a className="btn btn-icon btn-sm" href={fullUrl} target="_blank" rel="noreferrer" title="Открыть">
                            <ExternalLink size={14} />
                          </a>
                          <button className="btn btn-icon btn-sm btn-danger" onClick={() => void revoke(s.id)} title="Отозвать">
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
    </div>
  );
}
