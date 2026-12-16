# AuraCloud

Единое self-hosted файловое облако поверх обычной файловой системы сервера (на базе движка [SFTPGo](https://github.com/drakkan/sftpgo)), с собственным веб-порталом, десктопным клиентом Windows (`rclone` + `WinFsp`) и мобильным клиентом Android (форк Round Sync с SAF `DocumentsProvider`).

Все файлы на сервере хранятся как обычные файлы и каталоги без проприетарных контейнеров.

## Состав системы

- **`server/AuraCloud.Server/` + `server/web/`** — ASP.NET Core (`.NET 8`) служба Windows и React + TypeScript веб-портал (тёмная тема AetherShell по умолчанию + светлая AuraBrowser):
  - Файловый менеджер (drag-and-drop загрузка файлов и папок, превью фото/видео/аудио/PDF/текста, ZIP-архивы, поиск).
  - Общие ссылки и быстрый мастер подключения устройств (`auracloud://`, файл `.auracloud`, QR-код).
  - Единый режим «пользователь + администратор»: управление пользователями (квоты, права, домашние папки, роль админа), активные сеансы, блокировки Defender, обновления сервера из GitHub Releases.
- **`windows-client/`** — WPF Tray-приложение (`.NET 8`), монтирующее хранилище как локальный диск Windows (`Z:`) через `rclone` + `WinFsp`, с безопасным хранением пароля в DPAPI, импортом `auracloud://`/`.auracloud` и проверкой обновлений.
- **`android-client/`** — Android-клиент (`org.auracloud.app`) с поддержкой импорта `auracloud://`, протоколов SFTP и WebDAV, интеграцией в системный проводник «Файлы» (SAF `DocumentsProvider`) и проверкой обновлений из GitHub Releases.
- **`tools/AuraCloud.ReleaseTool/`** — утилита сборки манифеста `release.json`, генерации и проверки Ed25519-подписи (`release.sig`) и транзакционного обновления сервера.

## Безопасность обновлений

Все клиентские и серверные обновления проверяются по публичному ключу [`shared/release-public.pem`](shared/release-public.pem) (Ed25519) и контрольной сумме SHA-256 перед установкой. Приватные ключи, Android keystore и локальные серверные конфиги в репозиторий не включаются.

## Быстрый старт сервера

1. Установите и запустите SFTPGo на сервере (локальный API `127.0.0.1:18080`, SFTP `0.0.0.0:2022`, WebDAV `127.0.0.1:10080`).
2. Скопируйте [`server/AuraCloud.Server/server.example.json`](server/AuraCloud.Server/server.example.json) в `server.json` рядом с `AuraCloud.Server.exe` и заполните локальные адреса и сервисные учётные данные SFTPGo.
3. Зарегистрируйте `AuraCloud.Server.exe --config server.json` как службу Windows и проксируйте HTTP/WebDAV через Caddy или Nginx по HTTPS.
