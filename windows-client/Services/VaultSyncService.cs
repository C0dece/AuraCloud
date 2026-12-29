using System.IO;
using System.Text;
using System.Text.Json;
using AuraCloud.Models;

namespace AuraCloud.Services;

/// <summary>
/// Manages local encrypted offline vault cache, one-time DPAPI master-passphrase unlock,
/// container/service CRUD, and bidirectional E2EE sync with AuraCloud.Server.
/// </summary>
public sealed class VaultSyncService : IVaultClient, IDisposable
{
    private readonly SettingsAndSecrets _store;
    private readonly AuraCloudApiClient _api;
    private readonly string _cachePath;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _memLock = new();
    private readonly CancellationTokenSource _cts = new();

    private VaultDocument _doc = new();
    private string? _masterPassphrase;
    private long _revision;
    private bool _dirty;
    private bool _hasCacheOnDisk;
    private DateTimeOffset? _lastSyncUtc;

    public event Action? VaultChanged;

    public VaultSyncService(SettingsAndSecrets store, AuraCloudApiClient api)
    {
        _store = store;
        _api = api;
        _cachePath = Path.Combine(store.AppDataDir, "vault_cache.json");
        LoadFromDiskCache();

        // Background periodic sync every 60s when unlocked & online
        _ = Task.Run(BackgroundLoopAsync);
    }

    public bool IsUnlocked
    {
        get { lock (_memLock) return !string.IsNullOrEmpty(_masterPassphrase); }
    }

    public bool HasLocalCache
    {
        get { lock (_memLock) return _hasCacheOnDisk; }
    }

    public long Revision
    {
        get { lock (_memLock) return _revision; }
    }

    public bool IsDirty
    {
        get { lock (_memLock) return _dirty; }
    }

    public DateTimeOffset? LastSyncUtc
    {
        get { lock (_memLock) return _lastSyncUtc; }
    }

    public VaultDocument GetDocumentSnapshot()
    {
        lock (_memLock)
        {
            var json = JsonSerializer.Serialize(_doc, VaultCryptoService.JsonOptions);
            var copy = JsonSerializer.Deserialize<VaultDocument>(json, VaultCryptoService.JsonOptions) ?? new VaultDocument();
            copy.EnsureMigrated();
            return copy;
        }
    }

    private void LoadFromDiskCache()
    {
        lock (_memLock)
        {
            _hasCacheOnDisk = File.Exists(_cachePath);
            if (!_hasCacheOnDisk) return;

            try
            {
                var cache = JsonSerializer.Deserialize<LocalVaultCacheFile>(
                    File.ReadAllText(_cachePath, Encoding.UTF8),
                    VaultCryptoService.JsonOptions);
                if (cache is null) return;

                _revision = cache.Revision;
                _dirty = cache.Dirty;
                _lastSyncUtc = cache.UpdatedUtc;

                var savedPass = _store.LoadVaultMasterPassphrase();
                if (!string.IsNullOrEmpty(savedPass) && cache.Envelope is not null)
                {
                    var loaded = VaultCryptoService.DecryptJson<VaultDocument>(cache.Envelope, savedPass);
                    loaded.EnsureMigrated();
                    _doc = loaded;
                    _masterPassphrase = savedPass;
                }
            }
            catch
            {
                // Corrupt or mismatched DPAPI pass: keep _masterPassphrase null so user can re-enter once.
                _masterPassphrase = null;
            }
        }
    }

    public async Task<(bool Ok, string Message)> UnlockOrInitializeAsync(string passphrase, bool rememberInDpapi = true)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 4)
            return (false, "Введите мастер-пароль (минимум 4 символа).");

        // 1. Try local cache first (works completely offline!)
        LocalVaultCacheFile? localCache = null;
        if (File.Exists(_cachePath))
        {
            try
            {
                localCache = JsonSerializer.Deserialize<LocalVaultCacheFile>(
                    File.ReadAllText(_cachePath, Encoding.UTF8),
                    VaultCryptoService.JsonOptions);
            }
            catch { }
        }

        if (localCache?.Envelope is not null)
        {
            try
            {
                var doc = VaultCryptoService.DecryptJson<VaultDocument>(localCache.Envelope, passphrase);
                doc.EnsureMigrated();
                lock (_memLock)
                {
                    _doc = doc;
                    _masterPassphrase = passphrase;
                    _revision = localCache.Revision;
                    _dirty = localCache.Dirty;
                    _lastSyncUtc = localCache.UpdatedUtc;
                    _hasCacheOnDisk = true;
                }
                if (rememberInDpapi) _store.SaveVaultMasterPassphrase(passphrase);
                VaultChanged?.Invoke();
                _ = SyncNowAsync();
                return (true, "Сейф разблокирован из локального кэша.");
            }
            catch
            {
                // Maybe remote was updated with a new master password, or wrong password — try remote if online
            }
        }

        // 2. Try pulling from server
        var settings = _store.LoadSettings();
        var cloudPass = _store.LoadPassword();
        if (settings.IsAuthenticated && !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrWhiteSpace(cloudPass))
        {
            try
            {
                var baseUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    using var session = await _api.OpenSessionAsync(baseUrl, settings.Username, cloudPass, TimeSpan.FromSeconds(15));
                    var (env, rev, upd) = await _api.GetVaultStateAsync(session);
                    if (env is not null)
                    {
                        var doc = VaultCryptoService.DecryptJson<VaultDocument>(env, passphrase);
                        doc.EnsureMigrated();
                        lock (_memLock)
                        {
                            _doc = doc;
                            _masterPassphrase = passphrase;
                            _revision = rev;
                            _dirty = false;
                            _lastSyncUtc = upd ?? DateTimeOffset.UtcNow;
                        }
                        SaveCacheToDisk(env, rev, dirty: false, _lastSyncUtc);
                        if (rememberInDpapi) _store.SaveVaultMasterPassphrase(passphrase);
                        try { await _api.SyncVaultRecoveryAsync(session, passphrase); } catch { }
                        VaultChanged?.Invoke();
                        return (true, "Сейф загружен с сервера и сохранён локально.");
                    }

                    // Server has no vault yet -> create empty vault & upload
                    var fresh = new VaultDocument();
                    var freshEnv = VaultCryptoService.EncryptJson(fresh, passphrase);
                    var put = await _api.PutVaultStateAsync(session, freshEnv, 0, Environment.MachineName, Environment.MachineName, passphrase);
                    lock (_memLock)
                    {
                        _doc = fresh;
                        _masterPassphrase = passphrase;
                        _revision = put.Revision;
                        _dirty = false;
                        _lastSyncUtc = put.UpdatedUtc ?? DateTimeOffset.UtcNow;
                    }
                    SaveCacheToDisk(freshEnv, put.Revision, dirty: false, _lastSyncUtc);
                    if (rememberInDpapi) _store.SaveVaultMasterPassphrase(passphrase);
                    VaultChanged?.Invoke();
                    return (true, "Создан новый зашифрованный сейф.");
                }
            }
            catch (Exception ex) when (ex is not FormatException && ex is not System.Security.Cryptography.CryptographicException)
            {
                // Offline fallback if no local cache existed
                if (localCache?.Envelope is not null)
                    return (false, "Неверный мастер-пароль.");
            }
            catch
            {
                return (false, "Неверный мастер-пароль.");
            }
        }

        if (localCache?.Envelope is not null)
            return (false, "Неверный мастер-пароль.");

        // Pure offline creation
        var offlineDoc = new VaultDocument();
        var offlineEnv = VaultCryptoService.EncryptJson(offlineDoc, passphrase);
        lock (_memLock)
        {
            _doc = offlineDoc;
            _masterPassphrase = passphrase;
            _revision = 0;
            _dirty = true;
            _lastSyncUtc = DateTimeOffset.UtcNow;
        }
        SaveCacheToDisk(offlineEnv, 0, dirty: true, _lastSyncUtc);
        if (rememberInDpapi) _store.SaveVaultMasterPassphrase(passphrase);
        VaultChanged?.Invoke();
        return (true, "Локальный сейф создан (синхронизируется при подключении к серверу).");
    }

    public async Task<(bool Ok, string Message)> ChangeMasterPassphraseAsync(string currentPassphrase, string newPassphrase)
    {
        if (string.IsNullOrWhiteSpace(newPassphrase) || newPassphrase.Length < 4)
            return (false, "Новый мастер-пароль должен содержать минимум 4 символа.");

        lock (_memLock)
        {
            if (string.IsNullOrEmpty(_masterPassphrase))
                return (false, "Сначала разблокируйте сейф.");
            if (!string.Equals(_masterPassphrase, currentPassphrase, StringComparison.Ordinal))
                return (false, "Текущий мастер-пароль указан неверно.");
        }

        EncryptedEnvelope newEnv;
        long baseRev;
        lock (_memLock)
        {
            _doc.EnsureMigrated();
            _doc.UpdatedUtc = DateTime.UtcNow.ToString("O");
            newEnv = VaultCryptoService.EncryptJson(_doc, newPassphrase);
            _masterPassphrase = newPassphrase;
            _dirty = true;
            baseRev = _revision;
        }

        _store.SaveVaultMasterPassphrase(newPassphrase);
        SaveCacheToDisk(newEnv, baseRev, dirty: true, DateTimeOffset.UtcNow);

        // Push immediately to server if connected
        var settings = _store.LoadSettings();
        var cloudPass = _store.LoadPassword();
        if (settings.IsAuthenticated && !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrWhiteSpace(cloudPass))
        {
            try
            {
                var baseUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
                if (!string.IsNullOrWhiteSpace(baseUrl))
                {
                    using var session = await _api.OpenSessionAsync(baseUrl, settings.Username, cloudPass, TimeSpan.FromSeconds(15));
                    var res = await _api.PutVaultStateAsync(session, newEnv, baseRev, Environment.MachineName, Environment.MachineName, newPassphrase);
                    if (res.Conflict)
                    {
                        res = await _api.PutVaultStateAsync(session, newEnv, res.Revision, Environment.MachineName, Environment.MachineName, newPassphrase);
                    }
                    lock (_memLock)
                    {
                        _revision = res.Revision;
                        _dirty = false;
                        _lastSyncUtc = res.UpdatedUtc ?? DateTimeOffset.UtcNow;
                    }
                    SaveCacheToDisk(newEnv, res.Revision, dirty: false, _lastSyncUtc);
                    VaultChanged?.Invoke();
                    return (true, $"Мастер-пароль обновлён на сервере (ревизия #{res.Revision}).");
                }
            }
            catch (Exception ex)
            {
                VaultChanged?.Invoke();
                return (true, $"Мастер-пароль изменён локально (синхронизируется при сети: {ex.Message}).");
            }
        }

        VaultChanged?.Invoke();
        return (true, "Мастер-пароль изменён локально.");
    }

    public void Lock(bool clearSavedPassphrase = false)
    {
        lock (_memLock)
        {
            _masterPassphrase = null;
            _doc = new VaultDocument();
        }
        if (clearSavedPassphrase)
            _store.SaveVaultMasterPassphrase(string.Empty);
        VaultChanged?.Invoke();
    }

    public void UpdateVault(Action<VaultDocument> mutator)
    {
        EncryptedEnvelope env;
        long rev;
        lock (_memLock)
        {
            if (string.IsNullOrEmpty(_masterPassphrase)) return;
            _doc.EnsureMigrated();
            mutator(_doc);
            _doc.UpdatedUtc = DateTime.UtcNow.ToString("O");
            env = VaultCryptoService.EncryptJson(_doc, _masterPassphrase);
            _dirty = true;
            rev = _revision;
        }

        SaveCacheToDisk(env, rev, dirty: true, DateTimeOffset.UtcNow);
        VaultChanged?.Invoke();
        _ = SyncNowAsync();
    }

    public async Task<(bool Ok, string Message)> SyncNowAsync(CancellationToken ct = default)
    {
        string? pass;
        lock (_memLock)
        {
            pass = _masterPassphrase;
        }

        var settings = _store.LoadSettings();
        var cloudPass = _store.LoadPassword();
        if (!settings.IsAuthenticated || string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(cloudPass))
            return (false, "Нет активного подключения к AuraCloud.");

        if (!await _syncLock.WaitAsync(0, ct))
            return (true, "Синхронизация уже выполняется.");

        try
        {
            var baseUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
            if (string.IsNullOrWhiteSpace(baseUrl))
                return (false, "Сервер AuraCloud недоступен (работает локальный кэш).");

            using var session = await _api.OpenSessionAsync(baseUrl, settings.Username, cloudPass, TimeSpan.FromSeconds(15), ct);
            var (remoteEnv, remoteRev, remoteUpd) = await _api.GetVaultStateAsync(session, ct);

            if (string.IsNullOrEmpty(pass))
            {
                // Even while locked, refresh encrypted local cache from server if clean
                if (remoteEnv is not null && !_dirty && remoteRev != _revision)
                {
                    SaveCacheToDisk(remoteEnv, remoteRev, dirty: false, remoteUpd);
                    lock (_memLock)
                    {
                        _revision = remoteRev;
                        _lastSyncUtc = remoteUpd;
                    }
                    var savedPass = _store.LoadVaultMasterPassphrase();
                    if (!string.IsNullOrEmpty(savedPass))
                    {
                        try
                        {
                            var loaded = VaultCryptoService.DecryptJson<VaultDocument>(remoteEnv, savedPass);
                            loaded.EnsureMigrated();
                            lock (_memLock)
                            {
                                _doc = loaded;
                                _masterPassphrase = savedPass;
                            }
                            VaultChanged?.Invoke();
                        }
                        catch { }
                    }
                }
                return (true, "Локальный кэш обновлён.");
            }

            if (remoteEnv is null)
            {
                var snap = GetDocumentSnapshot();
                var env = VaultCryptoService.EncryptJson(snap, pass);
                var put = await _api.PutVaultStateAsync(session, env, remoteRev, Environment.MachineName, Environment.MachineName, pass, ct);
                lock (_memLock)
                {
                    _revision = put.Revision;
                    _dirty = false;
                    _lastSyncUtc = put.UpdatedUtc ?? DateTimeOffset.UtcNow;
                }
                SaveCacheToDisk(env, put.Revision, dirty: false, _lastSyncUtc);
                VaultChanged?.Invoke();
                return (true, "Сейф выгружен на сервер.");
            }

            if (!_dirty && remoteRev == _revision)
            {
                try { await _api.SyncVaultRecoveryAsync(session, pass, ct); } catch { }
                lock (_memLock) _lastSyncUtc = remoteUpd ?? _lastSyncUtc;
                return (true, "Актуально.");
            }

            // Merge remote & local if remote moved ahead or local has changes
            var localDoc = GetDocumentSnapshot();
            VaultDocument merged;
            if (remoteRev != _revision || !_dirty)
            {
                var remoteDoc = VaultCryptoService.DecryptJson<VaultDocument>(remoteEnv, pass);
                remoteDoc.EnsureMigrated();
                merged = _dirty ? MergeDocuments(localDoc, remoteDoc) : remoteDoc;
            }
            else
            {
                merged = localDoc;
            }

            if (!_dirty && remoteRev > _revision)
            {
                lock (_memLock)
                {
                    _doc = merged;
                    _revision = remoteRev;
                    _dirty = false;
                    _lastSyncUtc = remoteUpd ?? DateTimeOffset.UtcNow;
                }
                SaveCacheToDisk(remoteEnv, remoteRev, dirty: false, _lastSyncUtc);
                VaultChanged?.Invoke();
                return (true, $"Обновлено с сервера (#{remoteRev}).");
            }

            var outEnv = VaultCryptoService.EncryptJson(merged, pass);
            var res = await _api.PutVaultStateAsync(session, outEnv, remoteRev, Environment.MachineName, Environment.MachineName, pass, ct);
            if (res.Conflict && res.ConflictEnvelope is not null)
            {
                var conflictDoc = VaultCryptoService.DecryptJson<VaultDocument>(res.ConflictEnvelope, pass);
                conflictDoc.EnsureMigrated();
                merged = MergeDocuments(merged, conflictDoc);
                outEnv = VaultCryptoService.EncryptJson(merged, pass);
                res = await _api.PutVaultStateAsync(session, outEnv, res.Revision, Environment.MachineName, Environment.MachineName, pass, ct);
            }

            lock (_memLock)
            {
                _doc = merged;
                _revision = res.Revision;
                _dirty = false;
                _lastSyncUtc = res.UpdatedUtc ?? DateTimeOffset.UtcNow;
            }
            SaveCacheToDisk(outEnv, res.Revision, dirty: false, _lastSyncUtc);
            VaultChanged?.Invoke();
            return (true, $"Синхронизировано (#{res.Revision}).");
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Master passphrase was changed on another device/server: lock cleanly and clear stale DPAPI secret
            Lock(clearSavedPassphrase: true);
            return (false, "Мастер-пароль был изменён на сервере. Введите новый мастер-пароль.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    private void SaveCacheToDisk(EncryptedEnvelope env, long revision, bool dirty, DateTimeOffset? updatedUtc)
    {
        try
        {
            var cache = new LocalVaultCacheFile
            {
                Revision = revision,
                Dirty = dirty,
                UpdatedUtc = updatedUtc,
                Envelope = env
            };
            var json = JsonSerializer.Serialize(cache, VaultCryptoService.JsonOptions);
            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, _cachePath, overwrite: true);
            lock (_memLock) _hasCacheOnDisk = true;
        }
        catch { }
    }

    public static VaultDocument MergeDocuments(VaultDocument local, VaultDocument remote)
    {
        var deleted = new Dictionary<string, string>(local.DeletedIds, StringComparer.OrdinalIgnoreCase);
        foreach (var kv in remote.DeletedIds)
        {
            if (!deleted.TryGetValue(kv.Key, out var cur) || ParseIso(kv.Value) > ParseIso(cur))
                deleted[kv.Key] = kv.Value;
        }

        return new VaultDocument
        {
            FormatVersion = 2,
            Folders = MergeList(local.Folders, remote.Folders, x => x.Id, x => x.UpdatedUtc, deleted),
            Containers = MergeList(local.Containers, remote.Containers, x => x.Id, x => x.UpdatedUtc, deleted),
            Services = MergeList(local.Services, remote.Services, x => x.Id, x => x.UpdatedUtc, deleted),
            Cards = MergeList(local.Cards, remote.Cards, x => x.Id, x => x.UpdatedUtc, deleted),
            Addresses = MergeList(local.Addresses, remote.Addresses, x => x.Id, x => x.UpdatedUtc, deleted),
            DeletedIds = deleted,
            UpdatedUtc = DateTime.UtcNow.ToString("O")
        };
    }

    private static List<T> MergeList<T>(
        IEnumerable<T> local,
        IEnumerable<T> remote,
        Func<T, string> getId,
        Func<T, string> getUpdated,
        Dictionary<string, string> deleted)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in local.Concat(remote))
        {
            var id = getId(item);
            var upd = ParseIso(getUpdated(item));
            if (deleted.TryGetValue(id, out var delStr) && ParseIso(delStr) >= upd)
                continue;
            if (!map.TryGetValue(id, out var existing) || upd > ParseIso(getUpdated(existing)))
                map[id] = item;
        }
        return map.Values.ToList();
    }

    private static DateTimeOffset ParseIso(string? iso) =>
        DateTimeOffset.TryParse(iso, out var dt) ? dt : DateTimeOffset.MinValue;

    private AuraCloudSession? _pollSession;
    private string? _pollSessionKey;

    private async Task BackgroundLoopAsync()
    {
        try { await Task.Delay(TimeSpan.FromSeconds(1), _cts.Token); } catch (OperationCanceledException) { return; }

        int fallbackCounter = 0;
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                var settings = _store.LoadSettings();
                var cloudPass = _store.LoadPassword();
                if (settings.IsAuthenticated && !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrWhiteSpace(cloudPass))
                {
                    if (IsDirty)
                    {
                        await SyncNowAsync(_cts.Token);
                    }
                    else
                    {
                        var baseUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
                        if (!string.IsNullOrWhiteSpace(baseUrl))
                        {
                            var key = $"{baseUrl}|{settings.Username}|{cloudPass}";
                            if (_pollSession is null || !string.Equals(_pollSessionKey, key, StringComparison.Ordinal))
                            {
                                _pollSession?.Dispose();
                                _pollSession = await _api.OpenSessionAsync(baseUrl, settings.Username, cloudPass, TimeSpan.FromSeconds(10), _cts.Token);
                                _pollSessionKey = key;
                            }

                            var revInfo = await _api.GetVaultRevisionAsync(_pollSession, _cts.Token);
                            if (revInfo is { } r)
                            {
                                if (r.Revision != Revision)
                                    await SyncNowAsync(_cts.Token);
                            }
                            else if (++fallbackCounter >= 5 && (IsUnlocked || HasLocalCache))
                            {
                                fallbackCounter = 0;
                                await SyncNowAsync(_cts.Token);
                            }
                        }
                    }
                }
            }
            catch (System.Net.Http.HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                _pollSession?.Dispose();
                _pollSession = null;
                _pollSessionKey = null;
            }
            catch (OperationCanceledException) { break; }
            catch
            {
                _pollSession?.Dispose();
                _pollSession = null;
                _pollSessionKey = null;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _pollSession?.Dispose();
        _syncLock.Dispose();
    }
}
