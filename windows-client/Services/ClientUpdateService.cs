using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraCloud.Models;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace AuraCloud.Services;

public sealed class ClientUpdateService : IDisposable
{
    private const int CurrentApiVersion = 1;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(20) };

    public ClientUpdateService()
    {
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraCloud-Windows/1.0");
    }

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public async Task<ClientUpdateInfo> CheckAsync(string githubRepo, string channel, CancellationToken ct = default)
    {
        var curStr = CurrentVersion;
        if (string.IsNullOrWhiteSpace(githubRepo) || !githubRepo.Contains('/'))
        {
            return new ClientUpdateInfo(curStr, false, null, null, null, null, null, false, "Репозиторий обновлений не настроен.");
        }

        var pubPemPath = Path.Combine(AppContext.BaseDirectory, "release-public.pem");
        if (!File.Exists(pubPemPath))
        {
            return new ClientUpdateInfo(curStr, false, null, null, null, null, null, false, "Не найден файл ключа release-public.pem.");
        }

        try
        {
            var feed = $"https://github.com/{githubRepo.Trim()}/releases/latest/download";
            var manifestBytes = await _http.GetByteArrayAsync($"{feed}/release.json", ct);
            var sigBytes = await _http.GetByteArrayAsync($"{feed}/release.sig", ct);
            var pubPem = await File.ReadAllTextAsync(pubPemPath, ct);

            if (!VerifyEd25519(manifestBytes, sigBytes, pubPem))
            {
                return new ClientUpdateInfo(curStr, false, null, null, null, null, null, false,
                    "Подпись Ed25519 файла обновлений не прошла проверку.");
            }

            var manifest = JsonSerializer.Deserialize<ManifestDoc>(manifestBytes);
            if (manifest is null || manifest.Format != 1)
            {
                return new ClientUpdateInfo(curStr, false, null, null, null, null, null, true,
                    "Неподдерживаемый формат release.json.");
            }

            var curVer = Version.Parse(curStr);
            var candidate = manifest.Artifacts
                .Where(a => a.Component == "windows-client" && a.Platform == "windows" && a.Arch == "x86_64" && a.Channel == channel)
                .Where(a => a.ApiMin <= CurrentApiVersion && CurrentApiVersion <= a.ApiMax)
                .Select(a => (Item: a, Ver: Version.Parse(a.Version.TrimStart('v'))))
                .Where(x => x.Ver > curVer)
                .OrderByDescending(x => x.Ver)
                .Select(x => x.Item)
                .FirstOrDefault();

            if (candidate is null)
            {
                return new ClientUpdateInfo(curStr, false, curStr, "У вас установлена актуальная версия клиента.", null, null, null, true, null);
            }

            return new ClientUpdateInfo(
                curStr,
                true,
                candidate.Version,
                candidate.Notes,
                candidate.Url,
                candidate.Size,
                candidate.Sha256,
                true,
                null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new ClientUpdateInfo(curStr, false, null, null, null, null, null, false, "Опубликованных релизов пока нет.");
        }
        catch (Exception ex)
        {
            return new ClientUpdateInfo(curStr, false, null, null, null, null, null, false, ex.Message);
        }
    }

    public async Task DownloadAndInstallAsync(ClientUpdateInfo info, RcloneMountService mountService, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.DownloadUrl) || string.IsNullOrWhiteSpace(info.Sha256))
            throw new InvalidOperationException("Отсутствуют данные для загрузки обновления.");
        if (!Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Разрешены только HTTPS-источники обновлений.");

        var workDir = Path.Combine(Path.GetTempPath(), "auracloud-win-update");
        if (Directory.Exists(workDir))
            Directory.Delete(workDir, recursive: true);
        Directory.CreateDirectory(workDir);

        var zipPath = Path.Combine(workDir, "update.zip");
        using (var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            await using var net = await resp.Content.ReadAsStreamAsync(ct);
            await using var fs = File.Create(zipPath);
            await net.CopyToAsync(fs, ct);
        }

        // Verify SHA-256
        await using (var fs = File.OpenRead(zipPath))
        {
            var actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
            if (!string.Equals(actual, info.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Контрольная сумма SHA-256 скачанного обновления не совпала.");
        }

        // Safely unmount drive before closing app
        if (mountService.IsMounted)
        {
            await mountService.UnmountAsync();
        }

        var installDir = AppContext.BaseDirectory.TrimEnd('\\');
        var exeName = Path.GetFileName(Environment.ProcessPath ?? Path.Combine(installDir, "AuraCloud.exe"));
        var pid = Environment.ProcessId;
        var scriptPath = Path.Combine(workDir, "apply.ps1");

        var script = $@"
$ErrorActionPreference = 'Stop'
Wait-Process -Id {pid} -Timeout 15 -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 700
Expand-Archive -Path '{zipPath.Replace("'", "''")}' -DestinationPath '{installDir.Replace("'", "''")}' -Force
Start-Process -FilePath '{Path.Combine(installDir, exeName).Replace("'", "''")}'
Remove-Item -Recurse -Force '{workDir.Replace("'", "''")}' -ErrorAction SilentlyContinue
";
        await File.WriteAllTextAsync(scriptPath, script, Encoding.UTF8, ct);

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    private static bool VerifyEd25519(byte[] payload, byte[] sigFileBytes, string publicKeyPem)
    {
        var sigBase64 = Encoding.ASCII.GetString(sigFileBytes).Trim();
        var signature = Convert.FromBase64String(sigBase64);
        using var sr = new StringReader(publicKeyPem);
        var reader = new PemReader(sr);
        var pubParam = reader.ReadObject() as Ed25519PublicKeyParameters;
        if (pubParam is null) return false;

        var verifier = new Ed25519Signer();
        verifier.Init(false, pubParam);
        verifier.BlockUpdate(payload, 0, payload.Length);
        return verifier.VerifySignature(signature);
    }

    public void Dispose() => _http.Dispose();

    private sealed class ManifestDoc
    {
        [JsonPropertyName("format")] public int Format { get; set; }
        [JsonPropertyName("artifacts")] public List<ArtifactDoc> Artifacts { get; set; } = new();
    }

    private sealed class ArtifactDoc
    {
        [JsonPropertyName("component")] public string Component { get; set; } = "";
        [JsonPropertyName("channel")] public string Channel { get; set; } = "";
        [JsonPropertyName("version")] public string Version { get; set; } = "";
        [JsonPropertyName("platform")] public string Platform { get; set; } = "";
        [JsonPropertyName("arch")] public string Arch { get; set; } = "";
        [JsonPropertyName("url")] public string Url { get; set; } = "";
        [JsonPropertyName("size")] public long Size { get; set; }
        [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
        [JsonPropertyName("apiMin")] public int ApiMin { get; set; }
        [JsonPropertyName("apiMax")] public int ApiMax { get; set; }
        [JsonPropertyName("notes")] public string Notes { get; set; } = "";
    }
}
