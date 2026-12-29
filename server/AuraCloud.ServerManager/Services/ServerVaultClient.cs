using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AuraCloud.Models;
using AuraCloud.Services;

namespace AuraCloud.ServerManager.Services;

/// <summary>
/// ServerManager implementation of IVaultClient talking to the local AuraCloud.Server API
/// with DPAPI-protected Bearer session, DPAPI-cached master passphrase, and local encrypted cache.
/// </summary>
public sealed class ServerVaultClient : IVaultClient, IDisposable
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("AuraCloud.ServerManager.Vault.v1");

    private readonly string _appDataDir;
    private readonly string _tokenPath;
    private readonly string _masterPath;
    private readonly string _cachePath;
    private readonly ServerMonitorService _monitor;
    private readonly string _baseUrl;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _memLock = new();

    private VaultDocument _doc = new();
    private string? _bearerToken;
    private string? _username;
    private string? _masterPassphrase;
    private long _revision;
    private bool _dirty;
    private bool _hasCacheOnDisk;

    public event Action? VaultChanged;

    public ServerVaultClient(ServerMonitorService monitor)
    {
        _monitor = monitor;
        _baseUrl = NormalizeBaseUrl(monitor.Config.ListenUrl);
        _appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AuraCloudServerManager");
        Directory.CreateDirectory(_appDataDir);
        _tokenPath = Path.Combine(_appDataDir, "vault_session.dpapi");
        _masterPath = Path.Combine(_appDataDir, "vault_master.dpapi");
        _cachePath = Path.Combine(_appDataDir, "vault_cache.json");

        var handler = new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(10) };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };

        LoadPersistedSessionAndCache();
        _ = Task.Run(BackgroundPollLoopAsync);
    }

    public bool IsSignedIn
    {
        get { lock (_memLock) return !string.IsNullOrEmpty(_bearerToken); }
    }

    public string? SignedInUsername
    {
        get { lock (_memLock) return _username; }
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

    public async Task<(bool Ok, string Message)> SignInAsync(string username, string password)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(password))
            return (false, "Введите логин и пароль пользователя AuraCloud.");

        try
        {
            var payload = JsonSerializer.Serialize(new { username = username.Trim(), password });
            using var resp = await _http.PostAsync(
                $"{_baseUrl}/api/auth/login",
                new StringContent(payload, Encoding.UTF8, "application/json"));
            var body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode)
            {
                try
                {
                    using var errDoc = JsonDocument.Parse(body);
                    if (errDoc.RootElement.TryGetProperty("error", out var eEl) && eEl.ValueKind == JsonValueKind.String)
                        return (false, eEl.GetString()!);
                }
                catch { }
                return (false, resp.StatusCode == HttpStatusCode.Unauthorized ? "Неверный логин или пароль." : $"HTTP {(int)resp.StatusCode}");
            }

            using var doc = JsonDocument.Parse(body);
            var token = doc.RootElement.TryGetProperty("token", out var tEl) ? tEl.GetString() : null;
            var canon = doc.RootElement.TryGetProperty("user", out var uEl) && uEl.TryGetProperty("username", out var unEl)
                ? unEl.GetString() ?? username.Trim()
                : username.Trim();
            if (string.IsNullOrWhiteSpace(token))
                return (false, "Сервер не вернул токен авторизации.");

            lock (_memLock)
            {
                _bearerToken = token;
                _username = canon;
            }
            SaveDpapiJson(_tokenPath, new PersistedSession(token, canon));
            await SyncNowAsync();
            VaultChanged?.Invoke();
            return (true, $"Подключено как {canon}");
        }
        catch (CryptographicException)
        {
            Lock(clearSavedPassphrase: true);
            return (false, "Мастер-пароль изменён на другом устройстве. Введите новый.");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public async Task<bool> SelectUserAsSuperAdminAsync(string username, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username)) return false;

        var ok = await EnsureLocalAdminSignedInAsync(username, syncAfter: false, ct);
        if (!ok) return false;

        string? canon;
        string? token;
        bool alreadyUnlocked;
        lock (_memLock)
        {
            canon = _username;
            token = _bearerToken;
            alreadyUnlocked = !string.IsNullOrEmpty(_masterPassphrase);
        }

        if (string.IsNullOrEmpty(canon) || string.IsNullOrEmpty(token))
            return false;

        if (!alreadyUnlocked)
        {
            var recPass = await _monitor.CreateCloudData().TryGetRecoveryPassphraseAsync(canon, ct);
            if (!string.IsNullOrWhiteSpace(recPass))
            {
                try
                {
                    var (env, rev) = await GetRemoteVaultAsync(token, ct);
                    if (env is not null)
                    {
                        var doc = VaultCryptoService.DecryptJson<VaultDocument>(env, recPass);
                        doc.EnsureMigrated();
                        lock (_memLock)
                        {
                            _doc = doc;
                            _masterPassphrase = recPass;
                            _revision = rev;
                            _dirty = false;
                        }
                        SaveCacheToDisk(env, rev, false);
                        SaveDpapiText(_masterPath, recPass);
                        VaultChanged?.Invoke();
                        return true;
                    }
                }
                catch { }
            }
        }

        await SyncNowAsync(ct);
        VaultChanged?.Invoke();
        return true;
    }

    public async Task ResetCurrentUserVaultAsync(CancellationToken ct = default)
    {
        string? uname;
        lock (_memLock) uname = _username;
        if (string.IsNullOrWhiteSpace(uname)) return;

        await _monitor.ResetUserVaultAsync(uname, ct);
        lock (_memLock)
        {
            _masterPassphrase = null;
            _doc = new VaultDocument();
            _revision = 0;
            _dirty = false;
        }
        try { if (File.Exists(_masterPath)) File.Delete(_masterPath); } catch { }
        try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { }
        _hasCacheOnDisk = false;
        VaultChanged?.Invoke();
    }

    public async Task<bool> EnsureLocalAdminSignedInAsync(string username, bool syncAfter = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(username)) return false;
        var secret = _monitor.EnsureSessionSecret();
        if (string.IsNullOrWhiteSpace(secret)) return false;

        try
        {
            var payload = JsonSerializer.Serialize(new { username = username.Trim(), sessionSecret = secret });
            using var resp = await _http.PostAsync(
                $"{_baseUrl}/api/admin/local-vault-token",
                new StringContent(payload, Encoding.UTF8, "application/json"),
                ct);
            if (!resp.IsSuccessStatusCode) return false;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var token = doc.RootElement.TryGetProperty("token", out var tEl) ? tEl.GetString() : null;
            var canon = doc.RootElement.TryGetProperty("username", out var uEl) ? uEl.GetString() ?? username.Trim() : username.Trim();
            if (string.IsNullOrWhiteSpace(token)) return false;

            bool switchedUser;
            lock (_memLock)
            {
                switchedUser = !string.Equals(_username, canon, StringComparison.OrdinalIgnoreCase);
                _bearerToken = token;
                _username = canon;
                if (switchedUser)
                {
                    _masterPassphrase = null;
                    _doc = new VaultDocument();
                    _revision = 0;
                    _dirty = false;
                }
            }
            SaveDpapiJson(_tokenPath, new PersistedSession(token, canon));
            if (switchedUser)
            {
                try { if (File.Exists(_masterPath)) File.Delete(_masterPath); } catch { }
                try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { }
                _hasCacheOnDisk = false;
            }
            if (syncAfter)
            {
                await SyncNowAsync(ct);
                VaultChanged?.Invoke();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void SignOut()
    {
        lock (_memLock)
        {
            _bearerToken = null;
            _username = null;
            _masterPassphrase = null;
            _doc = new VaultDocument();
        }
        try { if (File.Exists(_tokenPath)) File.Delete(_tokenPath); } catch { }
        try { if (File.Exists(_masterPath)) File.Delete(_masterPath); } catch { }
        try { if (File.Exists(_cachePath)) File.Delete(_cachePath); } catch { }
        _hasCacheOnDisk = false;
        VaultChanged?.Invoke();
    }

    public async Task<(bool Ok, string Message)> UnlockOrInitializeAsync(string passphrase, bool rememberInDpapi = true)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 4)
            return (false, "Введите мастер-пароль (минимум 4 символа).");

        LocalVaultCacheFile? localCache = null;
        if (File.Exists(_cachePath))
        {
            try
            {
                localCache = JsonSerializer.Deserialize<LocalVaultCacheFile>(
                    File.ReadAllText(_cachePath, Encoding.UTF8), VaultCryptoService.JsonOptions);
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
                    _hasCacheOnDisk = true;
                }
                if (rememberInDpapi) SaveDpapiText(_masterPath, passphrase);
                VaultChanged?.Invoke();
                _ = SyncNowAsync();
                return (true, "Сейф разблокирован.");
            }
            catch { }
        }

        var token = _bearerToken;
        if (string.IsNullOrEmpty(token) && !string.IsNullOrEmpty(_username))
        {
            await EnsureLocalAdminSignedInAsync(_username);
            token = _bearerToken;
        }
        if (!string.IsNullOrEmpty(token))
        {
            try
            {
                var (env, rev) = await GetRemoteVaultAsync(token);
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
                    }
                    SaveCacheToDisk(env, rev, false);
                    if (rememberInDpapi) SaveDpapiText(_masterPath, passphrase);
                    try { await SyncRemoteRecoveryAsync(token, passphrase); } catch { }
                    VaultChanged?.Invoke();
                    return (true, "Сейф загружен и разблокирован.");
                }

                var fresh = new VaultDocument();
                var freshEnv = VaultCryptoService.EncryptJson(fresh, passphrase);
                var (conflict, newRev, _) = await PutRemoteVaultAsync(token, freshEnv, 0, passphrase);
                if (!conflict)
                {
                    lock (_memLock)
                    {
                        _doc = fresh;
                        _masterPassphrase = passphrase;
                        _revision = newRev;
                        _dirty = false;
                    }
                    SaveCacheToDisk(freshEnv, newRev, false);
                    if (rememberInDpapi) SaveDpapiText(_masterPath, passphrase);
                    VaultChanged?.Invoke();
                    return (true, "Создан новый сейф.");
                }
            }
            catch (CryptographicException)
            {
                return (false, "Неверный мастер-пароль.");
            }
            catch (HttpRequestException ex)
            {
                return (false, $"Ошибка связи с сервером: {ex.Message}");
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        if (localCache?.Envelope is not null)
            return (false, "Неверный мастер-пароль.");

        return (false, "Не удалось загрузить сейф. Проверьте подключение к AuraCloud.Server.");
    }

    public async Task<(bool Ok, string Message)> ChangeMasterPassphraseAsync(string currentPassphrase, string newPassphrase)
    {
        if (string.IsNullOrWhiteSpace(newPassphrase) || newPassphrase.Length < 4)
            return (false, "Новый мастер-пароль должен содержать минимум 4 символа.");

        string? token;
        lock (_memLock)
        {
            if (string.IsNullOrEmpty(_masterPassphrase))
                return (false, "Сначала разблокируйте сейф.");
            // В суперадминском клиенте сервера текущий мастер-пароль можно оставить пустым
            if (!string.IsNullOrEmpty(currentPassphrase) && !string.Equals(_masterPassphrase, currentPassphrase, StringComparison.Ordinal))
                return (false, "Текущий мастер-пароль указан неверно.");
            token = _bearerToken;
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

        SaveDpapiText(_masterPath, newPassphrase);
        SaveCacheToDisk(newEnv, baseRev, dirty: true);

        if (!string.IsNullOrEmpty(token))
        {
            try
            {
                var (conflict, finalRev, _) = await PutRemoteVaultAsync(token, newEnv, baseRev, newPassphrase);
                if (conflict)
                    (_, finalRev, _) = await PutRemoteVaultAsync(token, newEnv, finalRev, newPassphrase);

                lock (_memLock) { _revision = finalRev; _dirty = false; }
                SaveCacheToDisk(newEnv, finalRev, dirty: false);
                VaultChanged?.Invoke();
                return (true, $"Мастер-пароль изменён на сервере (ревизия #{finalRev}).");
            }
            catch (Exception ex)
            {
                VaultChanged?.Invoke();
                return (true, $"Изменён локально, ошибка отправки на сервер: {ex.Message}");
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
            try { if (File.Exists(_masterPath)) File.Delete(_masterPath); } catch { }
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
        SaveCacheToDisk(env, rev, true);
        VaultChanged?.Invoke();
        _ = SyncNowAsync();
    }

    public async Task<(bool Ok, string Message)> SyncNowAsync(CancellationToken ct = default)
    {
        string? token;
        string? pass;
        lock (_memLock)
        {
            token = _bearerToken;
            pass = _masterPassphrase;
        }
        if (string.IsNullOrEmpty(token)) return (false, "Требуется вход в учётную запись.");
        if (!await _syncLock.WaitAsync(0, ct)) return (true, "Синхронизация уже выполняется.");

        try
        {
            var (remoteEnv, remoteRev) = await GetRemoteVaultAsync(token, ct);
            if (string.IsNullOrEmpty(pass))
            {
                if (remoteEnv is not null && !_dirty && remoteRev != _revision)
                {
                    SaveCacheToDisk(remoteEnv, remoteRev, false);
                    lock (_memLock) _revision = remoteRev;
                }
                if (remoteEnv is not null && !string.IsNullOrEmpty(_username))
                {
                    var recPass = await _monitor.CreateCloudData().TryGetRecoveryPassphraseAsync(_username, ct);
                    if (!string.IsNullOrWhiteSpace(recPass))
                    {
                        try
                        {
                            var loaded = VaultCryptoService.DecryptJson<VaultDocument>(remoteEnv, recPass);
                            loaded.EnsureMigrated();
                            lock (_memLock)
                            {
                                _doc = loaded;
                                _masterPassphrase = recPass;
                                _revision = remoteRev;
                                _dirty = false;
                            }
                            SaveCacheToDisk(remoteEnv, remoteRev, false);
                            SaveDpapiText(_masterPath, recPass);
                            VaultChanged?.Invoke();
                            return (true, $"Открыто (#{remoteRev}).");
                        }
                        catch { }
                    }
                }
                return (true, "Кэш обновлён.");
            }

            if (remoteEnv is null)
            {
                var snap = GetDocumentSnapshot();
                var env = VaultCryptoService.EncryptJson(snap, pass);
                var (_, newRev, _) = await PutRemoteVaultAsync(token, env, remoteRev, pass, ct);
                lock (_memLock) { _revision = newRev; _dirty = false; }
                SaveCacheToDisk(env, newRev, false);
                VaultChanged?.Invoke();
                return (true, $"Синхронизировано (#{newRev}).");
            }

            if (!_dirty && remoteRev == _revision)
            {
                try { await SyncRemoteRecoveryAsync(token, pass, ct); } catch { }
                return (true, $"Актуально (#{_revision}).");
            }

            var localDoc = GetDocumentSnapshot();
            var remoteDoc = VaultCryptoService.DecryptJson<VaultDocument>(remoteEnv, pass);
            remoteDoc.EnsureMigrated();

            if (!_dirty && remoteRev > _revision)
            {
                lock (_memLock) { _doc = remoteDoc; _revision = remoteRev; _dirty = false; }
                SaveCacheToDisk(remoteEnv, remoteRev, false);
                VaultChanged?.Invoke();
                return (true, $"Обновлено (#{remoteRev}).");
            }

            var merged = MergeDocuments(localDoc, remoteDoc);
            var outEnv = VaultCryptoService.EncryptJson(merged, pass);
            var (conflict, finalRev, conflictEnv) = await PutRemoteVaultAsync(token, outEnv, remoteRev, pass, ct);
            if (conflict && conflictEnv is not null)
            {
                var cDoc = VaultCryptoService.DecryptJson<VaultDocument>(conflictEnv, pass);
                cDoc.EnsureMigrated();
                merged = MergeDocuments(merged, cDoc);
                outEnv = VaultCryptoService.EncryptJson(merged, pass);
                (_, finalRev, _) = await PutRemoteVaultAsync(token, outEnv, finalRev, pass, ct);
            }

            lock (_memLock) { _doc = merged; _revision = finalRev; _dirty = false; }
            SaveCacheToDisk(outEnv, finalRev, false);
            VaultChanged?.Invoke();
            return (true, $"Синхронизировано (#{finalRev}).");
        }
        catch (CryptographicException)
        {
            // Пробуем автоматически подхватить обновлённый ключ восстановления пользователя на сервере
            if (!string.IsNullOrEmpty(_username) && !string.IsNullOrEmpty(token))
            {
                try
                {
                    var recPass = await _monitor.CreateCloudData().TryGetRecoveryPassphraseAsync(_username, ct);
                    if (!string.IsNullOrWhiteSpace(recPass))
                    {
                        var (freshEnv, freshRev) = await GetRemoteVaultAsync(token, ct);
                        if (freshEnv is not null)
                        {
                            var freshDoc = VaultCryptoService.DecryptJson<VaultDocument>(freshEnv, recPass);
                            freshDoc.EnsureMigrated();
                            lock (_memLock)
                            {
                                _doc = freshDoc;
                                _masterPassphrase = recPass;
                                _revision = freshRev;
                                _dirty = false;
                            }
                            SaveCacheToDisk(freshEnv, freshRev, false);
                            SaveDpapiText(_masterPath, recPass);
                            VaultChanged?.Invoke();
                            return (true, $"Обновлено (#{freshRev}).");
                        }
                    }
                }
                catch { }
            }
            Lock(clearSavedPassphrase: true);
            return (false, "Мастер-пароль изменён на другом устройстве. Введите новый.");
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

    private async Task<(EncryptedEnvelope? Envelope, long Revision)> GetRemoteVaultAsync(string token, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/api/vault/state");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var resp = await _http.SendAsync(req, ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(_username) && await EnsureLocalAdminSignedInAsync(_username, syncAfter: false, ct))
        {
            using var retryReq = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/api/vault/state");
            retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _bearerToken);
            using var retryResp = await _http.SendAsync(retryReq, ct);
            retryResp.EnsureSuccessStatusCode();
            return ParseVaultResponse(await retryResp.Content.ReadAsStringAsync(ct));
        }
        resp.EnsureSuccessStatusCode();
        return ParseVaultResponse(await resp.Content.ReadAsStringAsync(ct));
    }

    private static (EncryptedEnvelope? Envelope, long Revision) ParseVaultResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        EncryptedEnvelope? env = root.TryGetProperty("envelope", out var eEl) && eEl.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Deserialize<EncryptedEnvelope>(eEl.GetRawText(), VaultCryptoService.JsonOptions)
            : null;
        long rev = root.TryGetProperty("revision", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : 0;
        return (env, rev);
    }

    private async Task BackgroundPollLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(3), _cts.Token);
                string? token;
                long localRev;
                bool dirty;
                lock (_memLock)
                {
                    token = _bearerToken;
                    localRev = _revision;
                    dirty = _dirty;
                }
                if (string.IsNullOrEmpty(token)) continue;
                if (dirty)
                {
                    await SyncNowAsync(_cts.Token);
                    continue;
                }
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{_baseUrl}/api/vault/rev");
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var resp = await _http.SendAsync(req, _cts.Token);
                if (resp.StatusCode == HttpStatusCode.Unauthorized && !string.IsNullOrEmpty(_username))
                {
                    await EnsureLocalAdminSignedInAsync(_username, syncAfter: false, _cts.Token);
                    continue;
                }
                if (!resp.IsSuccessStatusCode) continue;
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(_cts.Token));
                var remoteRev = doc.RootElement.TryGetProperty("revision", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : 0;
                if (remoteRev != localRev)
                    await SyncNowAsync(_cts.Token);
            }
            catch (OperationCanceledException) { break; }
            catch { }
        }
    }

    private string? _recoverySyncedPass;

    private async Task SyncRemoteRecoveryAsync(string token, string passphrase, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || string.Equals(_recoverySyncedPass, passphrase, StringComparison.Ordinal))
            return;

        var payload = JsonSerializer.Serialize(new { passphrase }, VaultCryptoService.JsonOptions);
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/api/vault/recovery-sync");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        if (resp.IsSuccessStatusCode)
            _recoverySyncedPass = passphrase;
    }

    private async Task<(bool Conflict, long Revision, EncryptedEnvelope? ConflictEnv)> PutRemoteVaultAsync(
        string token, EncryptedEnvelope env, long expectedRevision, string? recoveryPassphrase = null, CancellationToken ct = default)
    {
        var payload = JsonSerializer.Serialize(new
        {
            envelope = env,
            expectedRevision,
            deviceId = $"server-ui-{Environment.MachineName}",
            deviceName = $"Панель сервера ({Environment.MachineName})",
            recoveryPassphrase
        }, VaultCryptoService.JsonOptions);
        using var req = new HttpRequestMessage(HttpMethod.Put, $"{_baseUrl}/api/vault/state");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);

        if (resp.StatusCode == HttpStatusCode.Conflict)
        {
            using var cDoc = JsonDocument.Parse(body);
            var cur = cDoc.RootElement.TryGetProperty("current", out var curEl) ? curEl : cDoc.RootElement;
            var cEnv = cur.TryGetProperty("envelope", out var eEl) && eEl.ValueKind == JsonValueKind.Object
                ? JsonSerializer.Deserialize<EncryptedEnvelope>(eEl.GetRawText(), VaultCryptoService.JsonOptions)
                : null;
            var cRev = cur.TryGetProperty("revision", out var rEl) && rEl.TryGetInt64(out var rv) ? rv : 0;
            return (true, cRev, cEnv);
        }

        resp.EnsureSuccessStatusCode();
        using var okDoc = JsonDocument.Parse(body);
        var okRev = okDoc.RootElement.TryGetProperty("revision", out var oEl) && oEl.TryGetInt64(out var ov) ? ov : 0;
        return (false, okRev, null);
    }

    private void LoadPersistedSessionAndCache()
    {
        var sess = LoadDpapiJson<PersistedSession>(_tokenPath);
        if (sess is not null)
        {
            _bearerToken = sess.Token;
            _username = sess.Username;
        }

        _hasCacheOnDisk = File.Exists(_cachePath);
        if (_hasCacheOnDisk)
        {
            try
            {
                var cache = JsonSerializer.Deserialize<LocalVaultCacheFile>(
                    File.ReadAllText(_cachePath, Encoding.UTF8), VaultCryptoService.JsonOptions);
                if (cache is not null)
                {
                    _revision = cache.Revision;
                    _dirty = cache.Dirty;
                    var master = LoadDpapiText(_masterPath);
                    if (!string.IsNullOrEmpty(master) && cache.Envelope is not null)
                    {
                        var loaded = VaultCryptoService.DecryptJson<VaultDocument>(cache.Envelope, master);
                        loaded.EnsureMigrated();
                        _doc = loaded;
                        _masterPassphrase = master;
                    }
                }
            }
            catch { }
        }
    }

    private void SaveCacheToDisk(EncryptedEnvelope env, long revision, bool dirty)
    {
        try
        {
            var cache = new LocalVaultCacheFile { Revision = revision, Dirty = dirty, UpdatedUtc = DateTimeOffset.UtcNow, Envelope = env };
            var tmp = _cachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cache, VaultCryptoService.JsonOptions), Encoding.UTF8);
            File.Move(tmp, _cachePath, overwrite: true);
            _hasCacheOnDisk = true;
        }
        catch { }
    }

    private static VaultDocument MergeDocuments(VaultDocument local, VaultDocument remote)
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

    private static List<T> MergeList<T>(IEnumerable<T> a, IEnumerable<T> b, Func<T, string> getId, Func<T, string> getUpd, Dictionary<string, string> deleted)
    {
        var map = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in a.Concat(b))
        {
            var id = getId(item);
            var upd = ParseIso(getUpd(item));
            if (deleted.TryGetValue(id, out var del) && ParseIso(del) >= upd) continue;
            if (!map.TryGetValue(id, out var ex) || upd > ParseIso(getUpd(ex))) map[id] = item;
        }
        return map.Values.ToList();
    }

    private static DateTimeOffset ParseIso(string? s) => DateTimeOffset.TryParse(s, out var dt) ? dt : DateTimeOffset.MinValue;

    private static string NormalizeBaseUrl(string listenUrl)
    {
        var raw = string.IsNullOrWhiteSpace(listenUrl) ? "http://127.0.0.1:18090" : listenUrl.Trim().TrimEnd('/');
        if (Uri.TryCreate(raw, UriKind.Absolute, out var u))
        {
            var host = u.Host is "0.0.0.0" or "*" or "+" ? "127.0.0.1" : u.Host;
            return $"{u.Scheme}://{host}:{u.Port}";
        }
        return "http://127.0.0.1:18090";
    }

    private static void SaveDpapiText(string path, string value)
    {
        try
        {
            var enc = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), DpapiEntropy, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(path, enc);
        }
        catch { }
    }

    private static string? LoadDpapiText(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), DpapiEntropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch { return null; }
    }

    private static void SaveDpapiJson<T>(string path, T value) => SaveDpapiText(path, JsonSerializer.Serialize(value));
    private static T? LoadDpapiJson<T>(string path)
    {
        var json = LoadDpapiText(path);
        return string.IsNullOrEmpty(json) ? default : JsonSerializer.Deserialize<T>(json);
    }

    public void Dispose()
    {
        _cts.Cancel();
        _cts.Dispose();
        _syncLock.Dispose();
        _http.Dispose();
    }

    private sealed record PersistedSession(string Token, string Username);
}
