param(
    [string]$Version = "1.1.0",
    [int]$VersionCode = 1100,
    [string]$Repo = "C0dece/AuraCloud",
    [string]$KeysDir = (Join-Path $env:LOCALAPPDATA "AuraCloudDev\keys"),
    [string]$Notes = "AuraCloud v1.1.0: новая иконка в стиле AuraBrowser, простое QR-подключение и Obsidian в Android, улучшения модулей обновления.",
    [switch]$PublishGithub
)

$ErrorActionPreference = "Stop"
$ver = $Version.TrimStart('v')
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root "dist"
$privKey = Join-Path $KeysDir "release-private.pem"
$pubKey = Join-Path $root "shared\release-public.pem"
$ksJsonPath = Join-Path $KeysDir "android-keystore.json"

if (!(Test-Path $privKey)) { throw "Не найден приватный ключ Ed25519: $privKey" }
if (!(Test-Path $pubKey))  { throw "Не найден публичный ключ Ed25519: $pubKey" }
if (!(Test-Path $ksJsonPath)) { throw "Не найден android-keystore.json: $ksJsonPath" }

$ksCfg = Get-Content $ksJsonPath -Raw | ConvertFrom-Json
if (!(Test-Path $ksCfg.storeFile)) { throw "Не найден keystore: $($ksCfg.storeFile)" }

Write-Host "=== AuraCloud Local Release v$ver ===" -ForegroundColor Cyan

# 1. Build Web SPA
Write-Host "[1/5] Сборка server/web..." -ForegroundColor Yellow
Push-Location (Join-Path $root "server\web")
npm run build
if ($LASTEXITCODE -ne 0) { Pop-Location; throw "npm run build failed" }
Pop-Location

# 2. Publish .NET projects
Write-Host "[2/5] Публикация .NET (Server, ServerManager, ReleaseTool, Windows Client)..." -ForegroundColor Yellow
if (Test-Path $dist) { Remove-Item -Recurse -Force $dist }
New-Item -ItemType Directory -Force -Path "$dist\server", "$dist\server\ui", "$dist\windows", "$dist\tool" | Out-Null

dotnet publish "$root\server\AuraCloud.Server\AuraCloud.Server.csproj" -c Release -r win-x64 --self-contained true -p:Version=$ver -o "$dist\server" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "AuraCloud.Server publish failed" }

dotnet publish "$root\server\AuraCloud.ServerManager\AuraCloud.ServerManager.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:Version=$ver -o "$dist\server\ui" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "AuraCloud.ServerManager publish failed" }

dotnet publish "$root\tools\AuraCloud.ReleaseTool\AuraCloud.ReleaseTool.csproj" -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:Version=$ver -o "$dist\tool" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "AuraCloud.ReleaseTool publish failed" }

Copy-Item "$dist\tool\AuraCloud.ReleaseTool.exe" -Destination "$dist\server\" -Force
Set-Content -Path "$dist\server\VERSION" -Value $ver -NoNewline

dotnet publish "$root\windows-client\AuraCloud.csproj" -c Release -r win-x64 --self-contained true -p:Version=$ver -o "$dist\windows" --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Windows client publish failed" }

Compress-Archive -Path "$dist\server\*" -DestinationPath "$dist\auracloud-server-v$ver-win-x64.zip" -CompressionLevel Optimal -Force
Compress-Archive -Path "$dist\windows\*" -DestinationPath "$dist\auracloud-windows-v$ver-win-x64.zip" -CompressionLevel Optimal -Force

# 3. Build signed Android Release APK
Write-Host "[3/5] Сборка и подпись Android Release APK..." -ForegroundColor Yellow
$env:AURACLOUD_KEYSTORE_PATH = $ksCfg.storeFile
$env:AURACLOUD_KEYSTORE_PASSWORD = $ksCfg.password
$env:AURACLOUD_KEY_ALIAS = $ksCfg.keyAlias
$env:AURACLOUD_KEY_PASSWORD = $ksCfg.password
try {
    Push-Location (Join-Path $root "android-client")
    .\gradlew.bat assembleOssRelease -PversionName="$ver" --no-daemon --max-workers=2
    if ($LASTEXITCODE -ne 0) { Pop-Location; throw "Android assembleOssRelease failed" }
    Pop-Location
} finally {
    Remove-Item Env:AURACLOUD_KEYSTORE_PATH, Env:AURACLOUD_KEYSTORE_PASSWORD, Env:AURACLOUD_KEY_ALIAS, Env:AURACLOUD_KEY_PASSWORD -ErrorAction SilentlyContinue
}

foreach ($abi in @("universal", "arm64-v8a", "armeabi-v7a", "x86_64")) {
    $match = Get-ChildItem "$root\android-client\app\build\outputs\apk\oss\release\*-$abi-release*.apk" -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($match) {
        Copy-Item $match.FullName -Destination "$dist\auracloud-v$ver-$abi-release.apk" -Force
    }
}

# 4. Build & sign release.json + release.sig
Write-Host "[4/5] Генерация и Ed25519-подпись release.json / release.sig..." -ForegroundColor Yellow
$tool = "$dist\tool\AuraCloud.ReleaseTool.exe"
& $tool build-manifest --version $ver --channel stable --repo $Repo --dist-dir $dist --out "$dist\release.json" --notes $Notes --version-code $VersionCode
if ($LASTEXITCODE -ne 0) { throw "build-manifest failed" }

& $tool sign --manifest "$dist\release.json" --key $privKey --out "$dist\release.sig"
if ($LASTEXITCODE -ne 0) { throw "sign failed" }

# 5. Verify all 3 components
Write-Host "[5/5] Проверка подписи и SHA-256..." -ForegroundColor Yellow
& $tool verify --manifest "$dist\release.json" --sig "$dist\release.sig" --public-key $pubKey --component server --platform windows --arch x86_64 --channel stable --current 1.0.0 --package "$dist\auracloud-server-v$ver-win-x64.zip"
if ($LASTEXITCODE -ne 0) { throw "verify server failed" }
& $tool verify --manifest "$dist\release.json" --sig "$dist\release.sig" --public-key $pubKey --component windows-client --platform windows --arch x86_64 --channel stable --current 1.0.0 --package "$dist\auracloud-windows-v$ver-win-x64.zip"
if ($LASTEXITCODE -ne 0) { throw "verify windows-client failed" }
& $tool verify --manifest "$dist\release.json" --sig "$dist\release.sig" --public-key $pubKey --component android-client --platform android --arch arm64-v8a --channel stable --current 1.0.0 --package "$dist\auracloud-v$ver-arm64-v8a-release.apk"
if ($LASTEXITCODE -ne 0) { throw "verify android-client failed" }

Get-Item "$dist\auracloud-server-v$ver-win-x64.zip", "$dist\auracloud-windows-v$ver-win-x64.zip", "$dist\auracloud-v$ver-*-release.apk", "$dist\release.json", "$dist\release.sig" |
    Select-Object Name, @{N='MB';E={[math]::Round($_.Length/1MB,2)}} | Format-Table -AutoSize

if ($PublishGithub) {
    $assets = Get-ChildItem "$dist\*" -File | Where-Object { $_.Name -match '^(auracloud-.*(\.zip|\.apk)|release\.(json|sig))$' } | ForEach-Object { $_.FullName }
    gh release create "v$ver" @assets --title "AuraCloud v$ver" --notes $Notes --latest
    if ($LASTEXITCODE -ne 0) { throw "gh release create failed" }
}

Write-Host "Локальный подписанный релиз v$ver ГОТОВ в $dist" -ForegroundColor Green
