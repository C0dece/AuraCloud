using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.OpenSsl;
using Org.BouncyCastle.Pkcs;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.X509;

namespace AuraCloud.ReleaseTool;

internal static class Program
{
    private const int CurrentApiVersion = 1;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            PrintUsage();
            return 1;
        }

        var cmd = args[0].ToLowerInvariant();
        var opts = ParseArgs(args.Skip(1).ToArray());

        try
        {
            return cmd switch
            {
                "keygen" => CmdKeygen(opts),
                "sign" => CmdSign(opts),
                "verify" => await CmdVerifyAsync(opts),
                "build-manifest" => CmdBuildManifest(opts),
                "apply-server" => await CmdApplyServerAsync(opts),
                _ => throw new ArgumentException($"Неизвестная команда: {cmd}")
            };
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Ошибка: {ex.Message}");
            return 2;
        }
    }

    private static int CmdKeygen(Dictionary<string, string> opts)
    {
        var outDir = GetReq(opts, "out-dir");
        Directory.CreateDirectory(outDir);

        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var pair = gen.GenerateKeyPair();

        var privInfo = PrivateKeyInfoFactory.CreatePrivateKeyInfo(pair.Private);
        var pubInfo = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(pair.Public);

        var privPath = Path.Combine(outDir, "release-private.pem");
        var pubPath = Path.Combine(outDir, "release-public.pem");

        using (var sw = new StreamWriter(privPath, false, new UTF8Encoding(false)))
        {
            var pem = new PemWriter(sw);
            pem.WriteObject(privInfo);
        }
        using (var sw = new StreamWriter(pubPath, false, new UTF8Encoding(false)))
        {
            var pem = new PemWriter(sw);
            pem.WriteObject(pubInfo);
        }

        Console.WriteLine($"Ключи Ed25519 созданы:\n  Private: {privPath}\n  Public:  {pubPath}");
        return 0;
    }

    private static int CmdSign(Dictionary<string, string> opts)
    {
        var manifestPath = GetReq(opts, "manifest");
        var keyPath = GetReq(opts, "key");
        var outPath = GetReq(opts, "out");

        var payload = File.ReadAllBytes(manifestPath);
        var privPem = File.ReadAllText(keyPath, Encoding.UTF8);
        using var sr = new StringReader(privPem);
        var reader = new PemReader(sr);
        var keyObj = reader.ReadObject();
        var privParam = keyObj as Ed25519PrivateKeyParameters
            ?? throw new InvalidOperationException("Неверный формат приватного ключа Ed25519 PEM.");

        var signer = new Ed25519Signer();
        signer.Init(true, privParam);
        signer.BlockUpdate(payload, 0, payload.Length);
        var signature = signer.GenerateSignature();

        File.WriteAllText(outPath, Convert.ToBase64String(signature) + "\n", new UTF8Encoding(false));
        Console.WriteLine($"Подпись сохранена в {outPath}");
        return 0;
    }

    private static int CmdBuildManifest(Dictionary<string, string> opts)
    {
        var version = GetReq(opts, "version").TrimStart('v');
        var channel = opts.GetValueOrDefault("channel", "stable");
        var repo = GetReq(opts, "repo"); // e.g. C0dece/AuraCloud
        var distDir = GetReq(opts, "dist-dir");
        var outPath = GetReq(opts, "out");
        var notes = opts.GetValueOrDefault("notes", $"Выпуск AuraCloud v{version}");
        var versionCode = int.Parse(opts.GetValueOrDefault("version-code", "100"));

        var artifacts = new List<ReleaseArtifact>();
        var baseUrl = $"https://github.com/{repo}/releases/download/v{version}";

        void TryAdd(string fileName, string component, string platform, string arch, int? vc = null)
        {
            var fullPath = Path.Combine(distDir, fileName);
            if (!File.Exists(fullPath)) return;
            artifacts.Add(new ReleaseArtifact
            {
                Component = component,
                Channel = channel,
                Version = version,
                VersionCode = vc,
                Platform = platform,
                Arch = arch,
                Url = $"{baseUrl}/{fileName}",
                Size = new FileInfo(fullPath).Length,
                Sha256 = ComputeSha256(fullPath),
                ApiMin = 1,
                ApiMax = 1,
                Notes = notes
            });
        }

        TryAdd($"auracloud-server-v{version}-win-x64.zip", "server", "windows", "x86_64");
        TryAdd($"auracloud-windows-v{version}-win-x64.zip", "windows-client", "windows", "x86_64");
        TryAdd($"auracloud-v{version}-arm64-v8a-release.apk", "android-client", "android", "arm64-v8a", versionCode + 7);
        TryAdd($"auracloud-v{version}-armeabi-v7a-release.apk", "android-client", "android", "armeabi-v7a", versionCode + 6);
        TryAdd($"auracloud-v{version}-x86_64-release.apk", "android-client", "android", "x86_64", versionCode + 9);
        TryAdd($"auracloud-v{version}-universal-release.apk", "android-client", "android", "universal", versionCode);

        if (artifacts.Count == 0)
            throw new InvalidOperationException($"В {distDir} не найдено ни одного артефакта для v{version}.");

        var manifest = new ReleaseManifest
        {
            Format = 1,
            PublishedAt = DateTimeOffset.UtcNow.ToString("O"),
            Artifacts = artifacts
        };

        var json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(outPath, json, new UTF8Encoding(false));
        Console.WriteLine($"Манифест сформирован ({artifacts.Count} артефактов): {outPath}");
        return 0;
    }

    private static async Task<int> CmdVerifyAsync(Dictionary<string, string> opts)
    {
        var manifestBytes = await LoadBytesAsync(GetReq(opts, "manifest"));
        var sigBytes = await LoadBytesAsync(GetReq(opts, "sig"));
        var pubPem = File.ReadAllText(GetReq(opts, "public-key"), Encoding.UTF8);

        if (!VerifyEd25519(manifestBytes, sigBytes, pubPem))
            throw new InvalidOperationException("Ed25519-подпись манифеста НЕДЕЙСТВИТЕЛЬНА.");

        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(manifestBytes)
            ?? throw new InvalidOperationException("Не удалось разобрать release.json.");
        if (manifest.Format != 1)
            throw new InvalidOperationException($"Неподдерживаемый формат манифеста: {manifest.Format}");

        var component = GetReq(opts, "component");
        var platform = GetReq(opts, "platform");
        var arch = GetReq(opts, "arch");
        var channel = opts.GetValueOrDefault("channel", "stable");
        var current = Version.Parse(GetReq(opts, "current").TrimStart('v'));

        var candidate = FindBestArtifact(manifest, component, platform, arch, channel, current);
        if (candidate is null)
        {
            Console.WriteLine("no newer compatible release");
            return 3;
        }

        if (opts.TryGetValue("package", out var pkgPath))
        {
            VerifyPackageFile(pkgPath, candidate);
        }

        Console.WriteLine($"VALID {candidate.Version} {candidate.Url} {candidate.Sha256}");
        return 0;
    }

    private static async Task<int> CmdApplyServerAsync(Dictionary<string, string> opts)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("apply-server поддерживается только на Windows.");

        var manifestUrl = GetReq(opts, "manifest");
        var sigUrl = GetReq(opts, "sig");
        var pubKeyPath = GetReq(opts, "public-key");
        var serviceName = opts.GetValueOrDefault("service", "AuraCloudServer");
        var installDir = GetReq(opts, "install-dir");
        var channel = opts.GetValueOrDefault("channel", "stable");
        var healthUrl = opts.GetValueOrDefault("health-url", "http://127.0.0.1:18090/healthz");

        var currentVer = await DetectServerVersionAsync(healthUrl, installDir);

        var manifestBytes = await LoadBytesAsync(manifestUrl);
        var sigBytes = await LoadBytesAsync(sigUrl);
        var pubPem = File.ReadAllText(pubKeyPath, Encoding.UTF8);

        if (!VerifyEd25519(manifestBytes, sigBytes, pubPem))
            throw new InvalidOperationException("Ed25519-подпись манифеста НЕДЕЙСТВИТЕЛЬНА.");

        var manifest = JsonSerializer.Deserialize<ReleaseManifest>(manifestBytes)
            ?? throw new InvalidOperationException("Некорректный JSON манифеста.");

        var candidate = FindBestArtifact(manifest, "server", "windows", "x86_64", channel, currentVer);
        if (candidate is null)
        {
            Console.WriteLine("no newer compatible release");
            return 0;
        }

        var stagingDir = Path.Combine(installDir, ".updates");
        Directory.CreateDirectory(stagingDir);
        var pkgPath = Path.Combine(stagingDir, $"server-{candidate.Version}.zip");
        var extractDir = Path.Combine(stagingDir, $"unpack-{candidate.Version}");
        var backupDir = Path.Combine(stagingDir, $"backup-{DateTime.UtcNow:yyyyMMddHHmmss}");

        Console.WriteLine($"Скачивание {candidate.Url}...");
        await DownloadFileAsync(candidate.Url, pkgPath);
        VerifyPackageFile(pkgPath, candidate);

        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
        ZipFile.ExtractToDirectory(pkgPath, extractDir, overwriteFiles: true);

        using var sc = new ServiceController(serviceName);
        var wasRunning = sc.Status == ServiceControllerStatus.Running;
        if (wasRunning)
        {
            Console.WriteLine($"Остановка службы {serviceName}...");
            sc.Stop();
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(30));
        }

        try
        {
            Directory.CreateDirectory(backupDir);
            foreach (var file in Directory.GetFiles(installDir))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("server.json", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                    continue;
                File.Copy(file, Path.Combine(backupDir, name), overwrite: true);
            }

            foreach (var file in Directory.GetFiles(extractDir))
            {
                var name = Path.GetFileName(file);
                if (name.Equals("server.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                File.Copy(file, Path.Combine(installDir, name), overwrite: true);
            }

            Console.WriteLine($"Запуск службы {serviceName}...");
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));

            if (!await WaitForHealthyAsync(healthUrl, TimeSpan.FromSeconds(20)))
                throw new InvalidOperationException("Сервер не прошёл проверку /healthz после обновления.");

            Console.WriteLine($"Installed v{candidate.Version}. Backup in {backupDir}");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Сбой обновления, выполняется откат: {ex.Message}");
            try
            {
                sc.Refresh();
                if (sc.Status != ServiceControllerStatus.Stopped)
                {
                    sc.Stop();
                    sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
                }
                if (Directory.Exists(backupDir))
                {
                    foreach (var file in Directory.GetFiles(backupDir))
                        File.Copy(file, Path.Combine(installDir, Path.GetFileName(file)), overwrite: true);
                }
                sc.Start();
                sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(20));
            }
            catch (Exception rollbackEx)
            {
                Console.Error.WriteLine($"Ошибка отката: {rollbackEx.Message}");
            }
            return 4;
        }
    }

    public static bool VerifyEd25519(byte[] payload, byte[] sigFileBytes, string publicKeyPem)
    {
        var sigBase64 = Encoding.ASCII.GetString(sigFileBytes).Trim();
        var signature = Convert.FromBase64String(sigBase64);

        using var sr = new StringReader(publicKeyPem);
        var reader = new PemReader(sr);
        var pubObj = reader.ReadObject();
        var pubParam = pubObj as Ed25519PublicKeyParameters
            ?? throw new InvalidOperationException("Неверный формат публичного ключа Ed25519 PEM.");

        var verifier = new Ed25519Signer();
        verifier.Init(false, pubParam);
        verifier.BlockUpdate(payload, 0, payload.Length);
        return verifier.VerifySignature(signature);
    }

    private static ReleaseArtifact? FindBestArtifact(
        ReleaseManifest manifest, string component, string platform, string arch, string channel, Version current)
    {
        return manifest.Artifacts
            .Where(a => a.Component == component && a.Platform == platform && a.Arch == arch && a.Channel == channel)
            .Where(a => a.ApiMin <= CurrentApiVersion && CurrentApiVersion <= a.ApiMax)
            .Select(a => (Artifact: a, Ver: Version.Parse(a.Version.TrimStart('v'))))
            .Where(x => x.Ver > current)
            .OrderByDescending(x => x.Ver)
            .Select(x => x.Artifact)
            .FirstOrDefault();
    }

    private static void VerifyPackageFile(string path, ReleaseArtifact expected)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length != expected.Size)
            throw new InvalidOperationException($"Размер файла {path} не совпадает (ожидалось {expected.Size}, получено {info.Length}).");

        var actualHash = ComputeSha256(path);
        if (!string.Equals(actualHash, expected.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"SHA-256 не совпадает (ожидалось {expected.Sha256}, получено {actualHash}).");
    }

    private static string ComputeSha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static async Task<Version> DetectServerVersionAsync(string healthUrl, string installDir)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var json = await http.GetStringAsync(healthUrl);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("version", out var v))
                return Version.Parse(v.GetString()!.TrimStart('v'));
        }
        catch { }

        var verFile = Path.Combine(installDir, "VERSION");
        if (File.Exists(verFile))
            return Version.Parse(File.ReadAllText(verFile).Trim().TrimStart('v'));

        return new Version(0, 0, 0);
    }

    private static async Task<bool> WaitForHealthyAsync(string healthUrl, TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                var resp = await http.GetAsync(healthUrl);
                if (resp.IsSuccessStatusCode) return true;
            }
            catch { }
            await Task.Delay(500);
        }
        return false;
    }

    private static async Task<byte[]> LoadBytesAsync(string pathOrUrl)
    {
        if (pathOrUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            pathOrUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraCloud-Updater/1.0");
            return await http.GetByteArrayAsync(pathOrUrl);
        }
        return await File.ReadAllBytesAsync(pathOrUrl);
    }

    private static async Task DownloadFileAsync(string url, string destPath)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("AuraCloud-Updater/1.0");
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        await using var fs = File.Create(destPath);
        await resp.Content.CopyToAsync(fs);
    }

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].StartsWith("--"))
            {
                var key = args[i][2..];
                var val = (i + 1 < args.Length && !args[i + 1].StartsWith("--")) ? args[++i] : "true";
                dict[key] = val;
            }
        }
        return dict;
    }

    private static string GetReq(Dictionary<string, string> opts, string key) =>
        opts.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val)
            ? val
            : throw new ArgumentException($"Не указан обязательный параметр --{key}");

    private static void PrintUsage()
    {
        Console.WriteLine("AuraCloud.ReleaseTool — подпись и проверка релизов Ed25519");
        Console.WriteLine("Команды: keygen | build-manifest | sign | verify | apply-server");
    }
}

public sealed class ReleaseManifest
{
    [JsonPropertyName("format")] public int Format { get; set; } = 1;
    [JsonPropertyName("publishedAt")] public string PublishedAt { get; set; } = string.Empty;
    [JsonPropertyName("artifacts")] public List<ReleaseArtifact> Artifacts { get; set; } = new();
}

public sealed class ReleaseArtifact
{
    [JsonPropertyName("component")] public string Component { get; set; } = string.Empty;
    [JsonPropertyName("channel")] public string Channel { get; set; } = "stable";
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;
    [JsonPropertyName("versionCode")] public int? VersionCode { get; set; }
    [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
    [JsonPropertyName("arch")] public string Arch { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = string.Empty;
    [JsonPropertyName("apiMin")] public int ApiMin { get; set; } = 1;
    [JsonPropertyName("apiMax")] public int ApiMax { get; set; } = 1;
    [JsonPropertyName("notes")] public string Notes { get; set; } = string.Empty;
}
