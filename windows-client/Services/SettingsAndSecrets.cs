using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Web;
using AuraCloud.Models;
using Microsoft.Win32;

namespace AuraCloud.Services;

/// <summary>
/// Persists non-sensitive settings to JSON and protects user password using Windows DPAPI (CurrentUser).
/// Also manages Windows startup registration and auracloud:// / .auracloud profile parsing.
/// </summary>
public sealed class SettingsAndSecrets
{
    private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AuraCloud";
    private const string LegacyRunValueName = "CodeceCloud";
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AuraCloud.DPAPI.v1");
    private static readonly byte[] LegacyDpapiEntropy = Encoding.UTF8.GetBytes("CodeceCloud.DPAPI.v1");
    private const string ExplorerFileShellKey = @"Software\Classes\*\shell\AuraCloudDownload";
    private const string ExplorerDirShellKey = @"Software\Classes\Directory\shell\AuraCloudDownload";
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly string _appDataDir;
    private readonly string _settingsPath;
    private readonly string _secretPath;
    private readonly string _vaultMasterPath;

    public string AppDataDir => _appDataDir;

    public SettingsAndSecrets(string? appDataOverride = null)
    {
        _appDataDir = appDataOverride
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuraCloud");
        Directory.CreateDirectory(_appDataDir);
        _settingsPath = Path.Combine(_appDataDir, "settings.json");
        _secretPath = Path.Combine(_appDataDir, "credentials.dpapi");
        _vaultMasterPath = Path.Combine(_appDataDir, "vault_master.dpapi");

        if (appDataOverride is null)
        {
            TryMigrateFromLegacy();
        }
    }

    private void TryMigrateFromLegacy()
    {
        if (File.Exists(_settingsPath)) return;
        var legacyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodeceCloud");
        var legacySettings = Path.Combine(legacyDir, "settings.json");
        if (!File.Exists(legacySettings)) return;

        try
        {
            var json = File.ReadAllText(legacySettings, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json);
            if (parsed is not null)
            {
                SaveSettings(parsed);
            }

            var legacySecret = Path.Combine(legacyDir, "credentials.dpapi");
            if (File.Exists(legacySecret) && !File.Exists(_secretPath))
            {
                var cipher = File.ReadAllBytes(legacySecret);
                var plain = ProtectedData.Unprotect(cipher, LegacyDpapiEntropy, DataProtectionScope.CurrentUser);
                SavePassword(Encoding.UTF8.GetString(plain));
            }
        }
        catch
        {
            // Ignore failed legacy migration cleanly.
        }
    }

    public AppSettings LoadSettings()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                var parsed = JsonSerializer.Deserialize<AppSettings>(json);
                if (parsed is not null)
                {
                    parsed.DriveLetter = NormalizeDriveLetter(parsed.DriveLetter);
                    if (string.IsNullOrWhiteSpace(parsed.GithubRepo))
                        parsed.GithubRepo = "C0dece/AuraCloud";
                    if (string.IsNullOrWhiteSpace(parsed.UpdateChannel))
                        parsed.UpdateChannel = "stable";
                    if (parsed.VfsCacheMode is not ("writes" or "full"))
                        parsed.VfsCacheMode = "full";
                    if (parsed.VfsCacheMaxSizeGb is < 5 or > 500)
                        parsed.VfsCacheMaxSizeGb = 25;
                    parsed.ExtraMounts ??= new();
                    parsed.OfflineMirrors ??= new();
                    return parsed;
                }
            }
        }
        catch
        {
            // Corrupted settings fall back to safe defaults.
        }

        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        settings.DriveLetter = NormalizeDriveLetter(settings.DriveLetter);
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        File.WriteAllText(_settingsPath, json, Encoding.UTF8);
    }

    public bool HasSavedPassword() => File.Exists(_secretPath) && new FileInfo(_secretPath).Length > 0;

    public string LoadPassword()
    {
        if (!File.Exists(_secretPath))
            return string.Empty;

        try
        {
            var cipher = File.ReadAllBytes(_secretPath);
            var plain = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SavePassword(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            if (File.Exists(_secretPath))
                File.Delete(_secretPath);
            return;
        }

        var plain = Encoding.UTF8.GetBytes(password);
        var cipher = ProtectedData.Protect(plain, DpapiEntropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_secretPath, cipher);
    }

    public bool HasVaultMasterPassphrase() => File.Exists(_vaultMasterPath) && new FileInfo(_vaultMasterPath).Length > 0;

    public string LoadVaultMasterPassphrase()
    {
        if (!File.Exists(_vaultMasterPath)) return string.Empty;
        try
        {
            var cipher = File.ReadAllBytes(_vaultMasterPath);
            var plain = ProtectedData.Unprotect(cipher, DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return string.Empty;
        }
    }

    public void SaveVaultMasterPassphrase(string passphrase)
    {
        if (string.IsNullOrEmpty(passphrase))
        {
            if (File.Exists(_vaultMasterPath)) File.Delete(_vaultMasterPath);
            return;
        }
        var plain = Encoding.UTF8.GetBytes(passphrase);
        var cipher = ProtectedData.Protect(plain, DpapiEntropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_vaultMasterPath, cipher);
    }

    public static ParsedConnectProfile? ParseConnectInput(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return null;

        var trimmed = rawInput.Trim();
        if (trimmed.StartsWith("auracloud://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return null;
            var q = HttpUtility.ParseQueryString(uri.Query);
            int? port = int.TryParse(q["port"], out var p) ? p : null;
            return new ParsedConnectProfile(
                q["web"],
                q["lanweb"],
                q["webdav"],
                q["sftp"],
                q["lan"],
                port,
                q["user"]);
        }

        if (trimmed.StartsWith("{"))
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            string? GetStr(string name) => root.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            int? port = root.TryGetProperty("sftpPort", out var pel) && pel.TryGetInt32(out var pv) ? pv : null;
            return new ParsedConnectProfile(
                GetStr("webUrl"),
                GetStr("lanWebUrl"),
                GetStr("webDavUrl"),
                GetStr("sftpHost"),
                GetStr("lanHost"),
                port,
                GetStr("username"));
        }

        return null;
    }

    public static bool IsStartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: false);
        return key?.GetValue(RunValueName) is string val && !string.IsNullOrWhiteSpace(val);
    }

    public static void SetStartupEnabled(bool enabled)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunRegistryPath, writable: true);

        key.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);

        if (enabled)
        {
            var exePath = Environment.ProcessPath ?? AppContext.BaseDirectory;
            key.SetValue(RunValueName, $"\"{exePath}\" --minimized");
        }
        else
        {
            key.DeleteValue(RunValueName, throwOnMissingValue: false);
        }
    }

    public static bool IsExplorerContextMenuEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(ExplorerFileShellKey, writable: false);
        return key is not null;
    }

    public static void SetExplorerContextMenuEnabled(bool enabled)
    {
        if (!enabled)
        {
            Registry.CurrentUser.DeleteSubKeyTree(ExplorerFileShellKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(ExplorerDirShellKey, throwOnMissingSubKey: false);
            return;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath)) return;

        foreach (var rootKey in new[] { ExplorerFileShellKey, ExplorerDirShellKey })
        {
            using var shellKey = Registry.CurrentUser.CreateSubKey(rootKey, writable: true);
            shellKey.SetValue(null, "Скачать через AuraCloud");
            shellKey.SetValue("Icon", $"\"{exePath}\",0");
            using var cmdKey = shellKey.CreateSubKey("command", writable: true);
            cmdKey.SetValue(null, $"\"{exePath}\" --download \"%1\"");
        }
    }

    public static string NormalizeDriveLetter(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "Z:";
        var ch = char.ToUpperInvariant(raw.Trim()[0]);
        return ch is >= 'D' and <= 'Z' ? $"{ch}:" : "Z:";
    }
}
