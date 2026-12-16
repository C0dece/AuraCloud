using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AuraCloud.Server.Models;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;

namespace AuraCloud.Server.Services;

public sealed record UpdateCheckResult(
    string CurrentVersion,
    bool UpdateAvailable,
    string? LatestVersion,
    string? Notes,
    string? DownloadUrl,
    long? Size,
    string? Sha256,
    bool SignatureVerified,
    string? Error);

public sealed class UpdateService
{
    private const int CurrentApiVersion = 1;
    private readonly ServerConfig _config;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public UpdateService(ServerConfig config)
    {
        _config = config;
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraCloud-Server/1.0");
    }

    public static string CurrentVersion
    {
        get
        {
            var verFile = Path.Combine(AppContext.BaseDirectory, "VERSION");
            if (File.Exists(verFile))
                return File.ReadAllText(verFile).Trim().TrimStart('v');
            return Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        }
    }

    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct)
    {
        var curStr = CurrentVersion;
        if (string.IsNullOrWhiteSpace(_config.GithubRepo) || !_config.GithubRepo.Contains('/'))
        {
            return new UpdateCheckResult(curStr, false, null, null, null, null, null, false,
                "Репозиторий обновлений GitHub не настроен.");
        }

        var pubPemPath = Path.Combine(AppContext.BaseDirectory, "release-public.pem");
        if (!File.Exists(pubPemPath))
        {
            return new UpdateCheckResult(curStr, false, null, null, null, null, null, false,
                "Отсутствует release-public.pem рядом с сервером.");
        }

        try
        {
            var feed = $"https://github.com/{_config.GithubRepo}/releases/latest/download";
            var manifestBytes = await _http.GetByteArrayAsync($"{feed}/release.json", ct);
            var sigBytes = await _http.GetByteArrayAsync($"{feed}/release.sig", ct);
            var pubPem = await File.ReadAllTextAsync(pubPemPath, ct);

            if (!VerifyEd25519(manifestBytes, sigBytes, pubPem))
            {
                return new UpdateCheckResult(curStr, false, null, null, null, null, null, false,
                    "Подпись Ed25519 манифеста недействительна.");
            }

            var manifest = JsonSerializer.Deserialize<ManifestDoc>(manifestBytes);
            if (manifest is null || manifest.Format != 1)
            {
                return new UpdateCheckResult(curStr, false, null, null, null, null, null, true,
                    "Неподдерживаемый формат release.json.");
            }

            var curVer = Version.Parse(curStr);
            var candidate = manifest.Artifacts
                .Where(a => a.Component == "server" && a.Platform == "windows" && a.Arch == "x86_64" && a.Channel == _config.UpdateChannel)
                .Where(a => a.ApiMin <= CurrentApiVersion && CurrentApiVersion <= a.ApiMax)
                .Select(a => (Item: a, Ver: Version.Parse(a.Version.TrimStart('v'))))
                .Where(x => x.Ver > curVer)
                .OrderByDescending(x => x.Ver)
                .Select(x => x.Item)
                .FirstOrDefault();

            if (candidate is null)
            {
                return new UpdateCheckResult(curStr, false, curStr, "Установлена актуальная версия.", null, null, null, true, null);
            }

            return new UpdateCheckResult(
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
            return new UpdateCheckResult(curStr, false, null, null, null, null, null, false,
                "Опубликованных релизов пока нет.");
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(curStr, false, null, null, null, null, null, false, ex.Message);
        }
    }

    public (bool Started, string Message) TriggerServerUpdate()
    {
        var toolPath = Path.Combine(AppContext.BaseDirectory, "AuraCloud.ReleaseTool.exe");
        var pubPemPath = Path.Combine(AppContext.BaseDirectory, "release-public.pem");
        if (!File.Exists(toolPath) || !File.Exists(pubPemPath))
            return (false, "Не найден AuraCloud.ReleaseTool.exe или release-public.pem в каталоге сервера.");

        var tempDir = Path.Combine(Path.GetTempPath(), "auracloud-updater");
        Directory.CreateDirectory(tempDir);
        var tempTool = Path.Combine(tempDir, "AuraCloud.ReleaseTool.exe");
        var tempPem = Path.Combine(tempDir, "release-public.pem");
        File.Copy(toolPath, tempTool, overwrite: true);
        File.Copy(pubPemPath, tempPem, overwrite: true);

        var feed = $"https://github.com/{_config.GithubRepo}/releases/latest/download";
        var installDir = AppContext.BaseDirectory.TrimEnd('\\');
        var args = $"apply-server --manifest \"{feed}/release.json\" --sig \"{feed}/release.sig\" --public-key \"{tempPem}\" --service \"{_config.ServiceName}\" --install-dir \"{installDir}\" --channel \"{_config.UpdateChannel}\" --health-url \"{_config.ListenUrl.TrimEnd('/')}/healthz\"";

        Process.Start(new ProcessStartInfo
        {
            FileName = tempTool,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = tempDir
        });

        return (true, "Запущено транзакционное обновление сервера. Страница перезагрузится автоматически через несколько секунд.");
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
