# AGENTS.md — AuraCloud

## Обзор проекта
**AuraCloud** — единая self-hosted система личного и командного файлового облака поверх обычной файловой системы сервера (на базе движка `SFTPGo` + собственного веб-портала `AuraCloud.Server`), с десктопным клиентом Windows (`rclone` + `WinFsp`) и мобильным клиентом Android (форк Round Sync с SAF `DocumentsProvider`).

## Структура репозитория
- `server/`
  - `server/AuraCloud.Server/` — ASP.NET Core (`.NET 8`) веб-портал и BFF поверх SFTPGo REST API + прямое управление файлами/превью/обновлениями.
  - `server/AuraCloud.ServerManager/` — Windows WPF Tray UI-монитор для самого сервера (статус и управление службами `AuraCloudServer`/`SFTPGo`/`Caddy`, активные подключения, баны Defender, пользователи, логи и обновления).
  - `server/web/` — SPA-фронтенд на React + TypeScript + Vite (русский язык, тёмная тема AetherShell по умолчанию + светлая AuraBrowser).
- `windows-client/` — WPF Tray-клиент (`.NET 8`, `rclone` + `WinFsp`).
- `android-client/` — форк Round Sync (`org.auracloud.app`), `rclone` + `DocumentsProvider` (SAF) + обновления из GitHub Releases.
- `tools/AuraCloud.ReleaseTool/` — утилита генерации/проверки Ed25519-подписи `release.json`/`release.sig` и транзакционного обновления серверной службы.
- `.github/workflows/` — CI/CD сборка и публикация подписанных релизов в GitHub Releases.

## Правила безопасности и приватности
- **Запрещено** хардкодить в исходниках, конфигах, workflow и документации личные домены, IP-адреса, учётные данные, пароли, токены, приватные ключи Ed25519 и Android keystore.
- Локальные параметры конкретного рабочего сервера (при наличии) хранятся строго в untracked файлах (`.agents/SERVER.local.md`, `%LocalAppData%\AuraCloud\`, `C:\AuraCloud\server.json`).
- Все клиентские и серверные обновления проверяются по Ed25519-подписи (`release.sig`) и SHA-256 из `release.json`.
- После завершения доработок и сборки всегда закрывай запущенный старый экземпляр приложения пользователя и запускай новый собранный экземпляр.
