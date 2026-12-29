using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using AuraCloud.Server.Models;

namespace AuraCloud.Server.Services;

/// <summary>
/// Persists per-user Zero-Knowledge E2EE browser sync state and password vault envelopes
/// outside user file shares so they do not clutter SFTPGo folders.
/// </summary>
public sealed class CloudDataService
{
    public const int MaxSyncPayloadBytes = 32 * 1024 * 1024;
    public const int MaxVaultPayloadBytes = 32 * 1024 * 1024;
    private const int MaxVaultBackups = 10;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _dataRoot;
    private readonly string _usersRoot;
    private readonly byte[] _recoveryKey;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _userLocks = new(StringComparer.OrdinalIgnoreCase);

    public CloudDataService(ServerConfig config)
    {
        var recSource = !string.IsNullOrWhiteSpace(config.VaultRecoverySecret)
            ? config.VaultRecoverySecret
            : config.SessionSecret;
        _recoveryKey = SHA256.HashData(Encoding.UTF8.GetBytes(
            string.IsNullOrWhiteSpace(recSource) ? "auracloud-fallback-recovery-key" : recSource));

        if (!string.IsNullOrWhiteSpace(config.DataDir))
        {
            _dataRoot = Path.GetFullPath(config.DataDir);
        }
        else
        {
            var storageFull = Path.GetFullPath(config.StorageRoot);
            var parent = Path.GetDirectoryName(storageFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            _dataRoot = !string.IsNullOrWhiteSpace(parent)
                ? Path.Combine(parent, ".auracloud-data")
                : Path.Combine(AppContext.BaseDirectory, "data");
        }

        _usersRoot = Path.Combine(_dataRoot, "users");
        Directory.CreateDirectory(_usersRoot);
    }

    public string DataRoot => _dataRoot;

    public async Task<SyncStateDocument> GetSyncStateAsync(string username, CancellationToken ct)
    {
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var path = Path.Combine(GetUserDir(username), "sync_state.json");
            if (!File.Exists(path))
                return new SyncStateDocument();

            var json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
            return JsonSerializer.Deserialize<SyncStateDocument>(json, JsonOpts) ?? new SyncStateDocument();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(bool Ok, string? Error, SyncStateDocument? State)> PutSyncStateAsync(
        string username,
        SyncStateDocument incoming,
        CancellationToken ct)
    {
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            Directory.CreateDirectory(userDir);
            var path = Path.Combine(userDir, "sync_state.json");

            long prevRev = 0;
            if (File.Exists(path))
            {
                try
                {
                    var existing = JsonSerializer.Deserialize<SyncStateDocument>(
                        await File.ReadAllTextAsync(path, Encoding.UTF8, ct), JsonOpts);
                    if (existing is not null) prevRev = existing.Revision;
                }
                catch { }
            }

            var next = new SyncStateDocument
            {
                Manifest = incoming.Manifest,
                Slots = incoming.Slots ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                Revision = prevRev + 1,
                UpdatedUtc = DateTimeOffset.UtcNow
            };

            var serialized = JsonSerializer.Serialize(next, JsonOpts);
            if (Encoding.UTF8.GetByteCount(serialized) > MaxSyncPayloadBytes)
                return (false, "Размер синхронизируемых данных превышает допустимый лимит.", null);

            await WriteAtomicAsync(path, serialized, ct);
            return (true, null, next);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<VaultStateDocument> GetVaultStateAsync(string username, CancellationToken ct)
    {
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var path = Path.Combine(GetUserDir(username), "vault_state.json");
            if (!File.Exists(path))
                return new VaultStateDocument();

            var json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct);
            return JsonSerializer.Deserialize<VaultStateDocument>(json, JsonOpts) ?? new VaultStateDocument();
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(bool Ok, bool Conflict, string? Error, VaultStateDocument Current)> PutVaultStateAsync(
        string username,
        VaultStateRequest req,
        CancellationToken ct)
    {
        if (req.Envelope is null || req.Envelope.Value.ValueKind == JsonValueKind.Null)
            return (false, false, "Отсутствует зашифрованный контейнер сейфа.", new VaultStateDocument());

        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            Directory.CreateDirectory(userDir);
            var path = Path.Combine(userDir, "vault_state.json");

            var current = new VaultStateDocument();
            if (File.Exists(path))
            {
                try
                {
                    current = JsonSerializer.Deserialize<VaultStateDocument>(
                        await File.ReadAllTextAsync(path, Encoding.UTF8, ct), JsonOpts) ?? new VaultStateDocument();
                }
                catch { }
            }

            if (req.ExpectedRevision.HasValue && req.ExpectedRevision.Value != current.Revision)
            {
                return (false, true, "Сейф был обновлён на другом устройстве.", current);
            }

            if (File.Exists(path) && current.Revision > 0)
            {
                await BackupVaultSnapshotAsync(userDir, path, current.Revision, ct);
            }

            var next = new VaultStateDocument
            {
                Envelope = req.Envelope,
                Revision = current.Revision + 1,
                UpdatedUtc = DateTimeOffset.UtcNow,
                LastWriterDeviceId = req.DeviceId,
                LastWriterDeviceName = req.DeviceName
            };

            var serialized = JsonSerializer.Serialize(next, JsonOpts);
            if (Encoding.UTF8.GetByteCount(serialized) > MaxVaultPayloadBytes)
                return (false, false, "Размер сейфа превышает допустимый лимит.", current);

            await WriteAtomicAsync(path, serialized, ct);
            if (!string.IsNullOrWhiteSpace(req.RecoveryPassphrase))
            {
                await SaveRecoveryPassphraseInternalAsync(userDir, req.RecoveryPassphrase, ct);
            }
            return (true, false, null, next);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(bool HasVault, bool HasRecoveryKey, long Revision, DateTimeOffset? UpdatedUtc)> GetAdminVaultStatusAsync(
        string username,
        CancellationToken ct)
    {
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            var vaultPath = Path.Combine(userDir, "vault_state.json");
            var recPath = Path.Combine(userDir, "vault_recovery.enc");
            var hasVault = File.Exists(vaultPath);
            var hasRecovery = File.Exists(recPath);
            long rev = 0;
            DateTimeOffset? upd = null;
            if (hasVault)
            {
                try
                {
                    var cur = JsonSerializer.Deserialize<VaultStateDocument>(
                        await File.ReadAllTextAsync(vaultPath, Encoding.UTF8, ct), JsonOpts);
                    if (cur is not null)
                    {
                        rev = cur.Revision;
                        upd = cur.UpdatedUtc;
                        hasVault = cur.Envelope is not null && cur.Envelope.Value.ValueKind == JsonValueKind.Object;
                    }
                }
                catch { }
            }
            return (hasVault, hasRecovery, rev, upd);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task SaveRecoveryPassphraseAsync(string username, string passphrase, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(passphrase)) return;
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            Directory.CreateDirectory(userDir);
            await SaveRecoveryPassphraseInternalAsync(userDir, passphrase, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<string?> TryGetRecoveryPassphraseAsync(string username, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            return await LoadRecoveryPassphraseInternalAsync(userDir, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<(bool Ok, string? Error, long Revision)> AdminSetVaultMasterPasswordAsync(
        string username,
        string newMasterPassword,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(newMasterPassword) || newMasterPassword.Length < 4)
            return (false, "Новый мастер-пароль должен содержать минимум 4 символа.", 0);

        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            Directory.CreateDirectory(userDir);
            var vaultPath = Path.Combine(userDir, "vault_state.json");

            VaultStateDocument current = new();
            bool hasExistingEnvelope = false;
            if (File.Exists(vaultPath))
            {
                try
                {
                    current = JsonSerializer.Deserialize<VaultStateDocument>(
                        await File.ReadAllTextAsync(vaultPath, Encoding.UTF8, ct), JsonOpts) ?? new VaultStateDocument();
                    hasExistingEnvelope = current.Envelope is not null && current.Envelope.Value.ValueKind == JsonValueKind.Object;
                }
                catch { }
            }

            byte[] plainVaultBytes;
            if (!hasExistingEnvelope)
            {
                var emptyJson = JsonSerializer.Serialize(new
                {
                    formatVersion = 2,
                    folders = Array.Empty<object>(),
                    containers = Array.Empty<object>(),
                    services = Array.Empty<object>(),
                    cards = Array.Empty<object>(),
                    addresses = Array.Empty<object>(),
                    deletedIds = new Dictionary<string, string>(),
                    updatedUtc = DateTime.UtcNow.ToString("O")
                });
                plainVaultBytes = Encoding.UTF8.GetBytes(emptyJson);
            }
            else
            {
                var oldPass = await LoadRecoveryPassphraseInternalAsync(userDir, ct);
                if (string.IsNullOrEmpty(oldPass))
                {
                    return (false, "У пользователя ещё не сохранён серверный ключ восстановления. Пользователь должен один раз открыть сейф или можно выполнить сброс сейфа.", current.Revision);
                }

                try
                {
                    var env = JsonSerializer.Deserialize<ServerEnvelope>(current.Envelope!.Value.GetRawText(), JsonOpts)
                        ?? throw new InvalidDataException("Invalid envelope.");
                    plainVaultBytes = DecryptServerEnvelope(env, oldPass);
                }
                catch
                {
                    return (false, "Не удалось расшифровать текущий сейф ключом восстановления. Выполните сброс сейфа или попросите пользователя зайти в «Пароли».", current.Revision);
                }

                await BackupVaultSnapshotAsync(userDir, vaultPath, current.Revision, ct);
            }

            var newEnv = EncryptServerEnvelope(plainVaultBytes, newMasterPassword);
            var envElem = JsonSerializer.SerializeToElement(newEnv, JsonOpts);
            var next = new VaultStateDocument
            {
                Envelope = envElem,
                Revision = current.Revision + 1,
                UpdatedUtc = DateTimeOffset.UtcNow,
                LastWriterDeviceId = "admin-portal",
                LastWriterDeviceName = "Администратор AuraCloud"
            };

            await WriteAtomicAsync(vaultPath, JsonSerializer.Serialize(next, JsonOpts), ct);
            await SaveRecoveryPassphraseInternalAsync(userDir, newMasterPassword, ct);
            return (true, null, next.Revision);
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<bool> ResetVaultStateAsync(string username, CancellationToken ct)
    {
        var gate = GetLock(username);
        await gate.WaitAsync(ct);
        try
        {
            var userDir = GetUserDir(username);
            var path = Path.Combine(userDir, "vault_state.json");
            if (!File.Exists(path)) return true;

            try
            {
                var current = JsonSerializer.Deserialize<VaultStateDocument>(
                    await File.ReadAllTextAsync(path, Encoding.UTF8, ct), JsonOpts);
                await BackupVaultSnapshotAsync(userDir, path, current?.Revision ?? 0, ct);
            }
            catch { }

            File.Delete(path);
            var recPath = Path.Combine(userDir, "vault_recovery.enc");
            if (File.Exists(recPath)) File.Delete(recPath);
            return true;
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task RenameUserDataAsync(string oldUsername, string newUsername, CancellationToken ct)
    {
        if (string.Equals(oldUsername, newUsername, StringComparison.OrdinalIgnoreCase))
            return;

        var oldDir = GetUserDir(oldUsername);
        var newDir = GetUserDir(newUsername);
        if (!Directory.Exists(oldDir) || Directory.Exists(newDir))
            return;

        var g1 = GetLock(oldUsername);
        var g2 = GetLock(newUsername);
        await g1.WaitAsync(ct);
        await g2.WaitAsync(ct);
        try
        {
            if (Directory.Exists(oldDir) && !Directory.Exists(newDir))
                Directory.Move(oldDir, newDir);
        }
        finally
        {
            g2.Release();
            g1.Release();
        }
    }

    private SemaphoreSlim GetLock(string username) =>
        _userLocks.GetOrAdd(username.Trim().ToLowerInvariant(), _ => new SemaphoreSlim(1, 1));

    private string GetUserDir(string username)
    {
        var normalized = username.Trim().ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12].ToLowerInvariant();
        var safeChars = normalized.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var prefix = new string(safeChars).Trim('_');
        if (prefix.Length > 32) prefix = prefix[..32];
        if (string.IsNullOrEmpty(prefix)) prefix = "user";
        return Path.Combine(_usersRoot, $"{prefix}_{hash}");
    }

    private static async Task WriteAtomicAsync(string path, string content, CancellationToken ct)
    {
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, content, Encoding.UTF8, ct);
        File.Move(tmp, path, overwrite: true);
    }

    private static async Task BackupVaultSnapshotAsync(string userDir, string currentPath, long revision, CancellationToken ct)
    {
        try
        {
            var backupDir = Path.Combine(userDir, "vault_backups");
            Directory.CreateDirectory(backupDir);
            var backupPath = Path.Combine(backupDir, $"rev_{revision:D6}.json");
            if (!File.Exists(backupPath))
            {
                var raw = await File.ReadAllTextAsync(currentPath, Encoding.UTF8, ct);
                await File.WriteAllTextAsync(backupPath, raw, Encoding.UTF8, ct);
            }

            var backups = new DirectoryInfo(backupDir)
                .GetFiles("rev_*.json")
                .OrderByDescending(f => f.Name, StringComparer.OrdinalIgnoreCase)
                .Skip(MaxVaultBackups)
                .ToList();
            foreach (var old in backups)
            {
                try { old.Delete(); } catch { }
            }
        }
        catch { }
    }

    private async Task SaveRecoveryPassphraseInternalAsync(string userDir, string passphrase, CancellationToken ct)
    {
        var recPath = Path.Combine(userDir, "vault_recovery.enc");
        var plain = Encoding.UTF8.GetBytes(passphrase);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ctBytes = new byte[plain.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(_recoveryKey, 16))
        {
            aes.Encrypt(nonce, plain, ctBytes, tag);
        }
        var record = new RecoveryRecord(
            Convert.ToBase64String(nonce),
            Convert.ToBase64String(tag),
            Convert.ToBase64String(ctBytes),
            DateTimeOffset.UtcNow);
        await WriteAtomicAsync(recPath, JsonSerializer.Serialize(record, JsonOpts), ct);
    }

    private async Task<string?> LoadRecoveryPassphraseInternalAsync(string userDir, CancellationToken ct)
    {
        var recPath = Path.Combine(userDir, "vault_recovery.enc");
        if (!File.Exists(recPath)) return null;
        try
        {
            var rec = JsonSerializer.Deserialize<RecoveryRecord>(
                await File.ReadAllTextAsync(recPath, Encoding.UTF8, ct), JsonOpts);
            if (rec is null) return null;
            var nonce = Convert.FromBase64String(rec.NonceBase64);
            var tag = Convert.FromBase64String(rec.TagBase64);
            var cipher = Convert.FromBase64String(rec.CiphertextBase64);
            var plain = new byte[cipher.Length];
            using var aes = new AesGcm(_recoveryKey, 16);
            aes.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    private static ServerEnvelope EncryptServerEnvelope(byte[] plainBytes, string passphrase, int iterations = 600_000)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                gz.Write(plainBytes, 0, plainBytes.Length);
            compressed = ms.ToArray();
        }

        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, 32);
        var ciphertext = new byte[compressed.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, compressed, ciphertext, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return new ServerEnvelope
        {
            Version = 1,
            Kdf = "pbkdf2-sha256",
            Iterations = iterations,
            SaltBase64 = Convert.ToBase64String(salt),
            NonceBase64 = Convert.ToBase64String(nonce),
            TagBase64 = Convert.ToBase64String(tag),
            CiphertextBase64 = Convert.ToBase64String(ciphertext),
            Compressed = true
        };
    }

    private static byte[] DecryptServerEnvelope(ServerEnvelope env, string passphrase)
    {
        var salt = Convert.FromBase64String(env.SaltBase64);
        var nonce = Convert.FromBase64String(env.NonceBase64);
        var tag = Convert.FromBase64String(env.TagBase64);
        var ciphertext = Convert.FromBase64String(env.CiphertextBase64);
        var iterations = env.Iterations > 0 ? env.Iterations : 600_000;
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(passphrase), salt, iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, ciphertext, tag, plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        if (!env.Compressed) return plain;
        using var src = new MemoryStream(plain);
        using var gz = new GZipStream(src, CompressionMode.Decompress);
        using var dst = new MemoryStream();
        gz.CopyTo(dst);
        return dst.ToArray();
    }

    private sealed record RecoveryRecord(
        string NonceBase64,
        string TagBase64,
        string CiphertextBase64,
        DateTimeOffset UpdatedUtc);

    private sealed class ServerEnvelope
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("kdf")] public string Kdf { get; set; } = "pbkdf2-sha256";
        [JsonPropertyName("iterations")] public int Iterations { get; set; } = 600_000;
        [JsonPropertyName("saltBase64")] public string SaltBase64 { get; set; } = string.Empty;
        [JsonPropertyName("nonceBase64")] public string NonceBase64 { get; set; } = string.Empty;
        [JsonPropertyName("tagBase64")] public string TagBase64 { get; set; } = string.Empty;
        [JsonPropertyName("ciphertextBase64")] public string CiphertextBase64 { get; set; } = string.Empty;
        [JsonPropertyName("compressed")] public bool Compressed { get; set; } = true;
    }
}
