import { useEffect, useState } from "react";
import { Copy, Download, Laptop, Smartphone } from "lucide-react";
import { api } from "../api";
import type { DeviceProfileDto } from "../types";

export function ConnectView({ notify }: { notify: (msg: string) => void }) {
  const [profile, setProfile] = useState<DeviceProfileDto | null>(null);
  const [error, setError] = useState<string | null>(null);

  useEffect(() => {
    api
      .deviceProfile()
      .then(setProfile)
      .catch((e) => setError(e instanceof Error ? e.message : "Не удалось получить профиль подключения."));
  }, []);

  const copyText = async (label: string, val: string) => {
    await navigator.clipboard.writeText(val);
    notify(`${label} скопирован`);
  };

  const downloadFileProfile = () => {
    if (!profile) return;
    const blob = new Blob([profile.profileJson], { type: "application/json" });
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = `auracloud-${profile.username}.auracloud`;
    a.click();
    setTimeout(() => URL.revokeObjectURL(url), 4000);
    notify("Файл профиля .auracloud сохранён");
  };

  if (error) {
    return (
      <div className="content-inner">
        <div className="alert alert-danger">{error}</div>
      </div>
    );
  }

  if (!profile) {
    return (
      <div className="content-inner">
        <div className="surface surface-pad">Подготовка профиля подключения...</div>
      </div>
    );
  }

  return (
    <div className="content-inner">
      <div className="surface surface-pad">
        <div className="split-grid">
          <div style={{ display: "flex", flexDirection: "column", gap: 12 }}>
            <div className="qr-frame" dangerouslySetInnerHTML={{ __html: profile.qrSvg }} />
            <div style={{ fontSize: 12, color: "var(--text-secondary)", textAlign: "center" }}>
              Отсканируйте в приложении AuraCloud для Android — подставятся адреса, порт и логин. Пароль вводится отдельно на устройстве.
            </div>
          </div>

          <div style={{ display: "flex", flexDirection: "column", gap: 16 }}>
            <div>
              <h2 className="section-title">Быстрое подключение устройств</h2>
              <p className="section-sub">
                Используйте готовую ссылку, файл профиля или введите параметры вручную.
              </p>
            </div>

            <div className="toolbar-group">
              <button className="btn btn-primary" onClick={() => void copyText("Код подключения", profile.connectUrl)}>
                <Copy size={15} /> Скопировать ссылку auracloud://
              </button>
              <button className="btn" onClick={downloadFileProfile}>
                <Download size={15} /> Скачать профиль .auracloud
              </button>
            </div>

            <div className="kv-list">
              <div className="kv-row">
                <div className="kv-info">
                  <span className="kv-label">Логин</span>
                  <span className="kv-value mono">{profile.username}</span>
                </div>
                <button className="btn btn-sm" onClick={() => void copyText("Логин", profile.username)} aria-label="Копировать логин" title="Копировать логин">
                  <Copy size={13} />
                </button>
              </div>

              <div className="kv-row">
                <div className="kv-info">
                  <span className="kv-label">SFTP (рекомендуется для Windows и Android)</span>
                  <span className="kv-value mono tabular">
                    {profile.sftpHost}:{profile.sftpPort}
                  </span>
                </div>
                <button
                  className="btn btn-sm"
                  onClick={() => void copyText("SFTP-адрес", `${profile.sftpHost}:${profile.sftpPort}`)}
                  aria-label="Копировать SFTP-адрес"
                  title="Копировать SFTP-адрес"
                >
                  <Copy size={13} />
                </button>
              </div>

              <div className="kv-row">
                <div className="kv-info">
                  <span className="kv-label">WebDAV (HTTPS)</span>
                  <span className="kv-value mono">{profile.webDavUrl}</span>
                </div>
                <button className="btn btn-sm" onClick={() => void copyText("WebDAV URL", profile.webDavUrl)} aria-label="Копировать WebDAV URL" title="Копировать WebDAV URL">
                  <Copy size={13} />
                </button>
              </div>

              {profile.lanHost && (
                <div className="kv-row">
                  <div className="kv-info">
                    <span className="kv-label">Локальная сеть (прямое подключение рядом с сервером)</span>
                    <span className="kv-value mono tabular">
                      {profile.lanHost}:{profile.sftpPort}
                    </span>
                  </div>
                  <button
                    className="btn btn-sm"
                    onClick={() => void copyText("LAN-адрес", `${profile.lanHost}:${profile.sftpPort}`)}
                    aria-label="Копировать LAN-адрес"
                    title="Копировать LAN-адрес"
                  >
                    <Copy size={13} />
                  </button>
                </div>
              )}
            </div>

            <div style={{ display: "grid", gridTemplateColumns: "repeat(auto-fit, minmax(220px, 1fr))", gap: 12 }}>
              <div className="kv-row" style={{ alignItems: "flex-start" }}>
                <div className="kv-info" style={{ whiteSpace: "normal" }}>
                  <span style={{ display: "inline-flex", alignItems: "center", gap: 6, fontWeight: 600 }}>
                    <Laptop size={15} /> Windows-клиент
                  </span>
                  <span style={{ fontSize: 12, color: "var(--text-secondary)", marginTop: 4 }}>
                    Монтирует сетевые диски через rclone + WinFsp. Нажмите «Импорт ссылки» и введите свой пароль.
                  </span>
                </div>
              </div>

              <div className="kv-row" style={{ alignItems: "flex-start" }}>
                <div className="kv-info" style={{ whiteSpace: "normal" }}>
                  <span style={{ display: "inline-flex", alignItems: "center", gap: 6, fontWeight: 600 }}>
                    <Smartphone size={15} /> Android-клиент
                  </span>
                  <span style={{ fontSize: 12, color: "var(--text-secondary)", marginTop: 4 }}>
                    Отображает облако прямо в системном проводнике «Файлы» (SAF) и внутри приложения.
                  </span>
                </div>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  );
}
