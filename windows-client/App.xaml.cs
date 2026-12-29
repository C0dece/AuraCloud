using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;
using AuraCloud.Models;
using AuraCloud.Services;
using WinForms = System.Windows.Forms;

namespace AuraCloud;

public partial class App : System.Windows.Application
{
    private const string MutexName = "AuraCloud_SingleInstance_Mutex";
    private const string ShowEventName = "AuraCloud_ShowWindow_Event";
    private const string DownloadPipeName = "AuraCloud_Download_Pipe";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private CancellationTokenSource? _ipcCts;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _statusItem;
    private WinForms.ToolStripMenuItem? _toggleItem;
    private WinForms.ToolStripMenuItem? _openDriveItem;
    private WinForms.ToolStripMenuItem? _downloadsItem;
    private WinForms.ToolStripMenuItem? _passwordsItem;
    private WinForms.ToolStripMenuItem? _quickPassItem;

    private readonly SettingsAndSecrets _store = new();
    private readonly AuraCloudApiClient _apiClient = new();
    private readonly RcloneMountService _mountService = new();
    private VaultSyncService? _vaultService;
    private OfflineMirrorService? _offlineMirrorService;
    private GlobalHotkeyService? _hotkeyService;
    private QuickPassWindow? _quickPassWindow;
    private DownloadManagerService? _downloadManager;
    private MainWindow? _mainWindow;
    private bool _isExiting;
    private bool _isAuthorized;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var downloadArg = ParseDownloadArg(e.Args);
        var noMutex = e.Args.Contains("--no-mutex");
        if (!noMutex)
        {
            _instanceMutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                if (!string.IsNullOrWhiteSpace(downloadArg))
                {
                    TrySendDownloadToRunningInstance(downloadArg);
                }
                else if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existingEvent))
                {
                    existingEvent.Set();
                    existingEvent.Dispose();
                }
                Shutdown();
                return;
            }

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            StartShowWindowListener();
            StartDownloadPipeServer();
        }

        SessionEnding += (_, _) => PerformCleanShutdown();

        var settings = _store.LoadSettings();
        var password = _store.LoadPassword();
        _isAuthorized = IsStoredAuthValid(settings, password);
        ThemeService.Apply(settings.Theme);

        if (!noMutex && settings.ExplorerContextMenuEnabled)
        {
            try { SettingsAndSecrets.SetExplorerContextMenuEnabled(true); } catch { }
        }

        _downloadManager = new DownloadManagerService(_store, _apiClient);
        _downloadManager.TasksChanged += OnDownloadsChanged;
        _vaultService = new VaultSyncService(_store, _apiClient);
        _offlineMirrorService = new OfflineMirrorService(_store);
        if (!noMutex && _isAuthorized)
            _offlineMirrorService.ReloadWatchers();

        if (!noMutex)
        {
            _hotkeyService = new GlobalHotkeyService();
            _hotkeyService.HotkeyPressed += () => Dispatcher.Invoke(OpenQuickPicker);
            if (settings.GlobalHotkeyEnabled)
                _hotkeyService.TryRegister(settings.GlobalHotkeyGesture);
        }

        _mainWindow = new MainWindow(
            _store,
            _apiClient,
            _mountService,
            _downloadManager,
            _vaultService,
            _offlineMirrorService,
            OpenQuickPicker,
            ApplyGlobalHotkeySettings,
            RequestAppExit,
            OnAuthStateChanged,
            _isAuthorized);
        InitializeTrayIcon();
        ApplyTrayAuthState();
        _mountService.StateChanged += OnMountStateChanged;

        var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }

        if (!noMutex)
        {
            RcloneMountService.CleanupOrphanedAuraCloudRclone();
            await VerifyAndAutoConnectAsync(settings, password);
            if (!string.IsNullOrWhiteSpace(downloadArg))
            {
                HandleExternalDownloadRequest(downloadArg);
            }
        }
    }

    private static bool IsStoredAuthValid(AppSettings settings, string password)
    {
        if (!settings.IsAuthenticated) return false;
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password)) return false;
        return settings.Protocol == MountProtocol.Sftp
            ? !string.IsNullOrWhiteSpace(settings.SftpHost) || !string.IsNullOrWhiteSpace(settings.LanHost)
            : !string.IsNullOrWhiteSpace(settings.WebDavUrl);
    }

    private async Task VerifyAndAutoConnectAsync(AppSettings settings, string password)
    {
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
            return;

        var apiUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
        if (!string.IsNullOrWhiteSpace(apiUrl))
        {
            var check = await _apiClient.CheckUserAsync(apiUrl, settings.Username, password);
            if (check.Success)
            {
                var changed = !settings.IsAuthenticated;
                settings.IsAuthenticated = true;
                if (!string.IsNullOrWhiteSpace(check.CanonicalUsername) &&
                    !string.Equals(settings.Username, check.CanonicalUsername, StringComparison.Ordinal))
                {
                    settings.Username = check.CanonicalUsername;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(check.LanHost) && settings.LanHost != check.LanHost)
                {
                    settings.LanHost = check.LanHost;
                    changed = true;
                }
                if (!string.IsNullOrWhiteSpace(check.LanWebUrl) && settings.LanWebUrl != check.LanWebUrl)
                {
                    settings.LanWebUrl = check.LanWebUrl;
                    changed = true;
                }
                if (changed)
                    _store.SaveSettings(settings);
                OnAuthStateChanged(true);
                if (_vaultService is not null)
                    _ = _vaultService.SyncNowAsync();
            }
            else if (check.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                settings.IsAuthenticated = false;
                _store.SaveSettings(settings);
                _store.SavePassword(string.Empty);
                OnAuthStateChanged(false);
                return;
            }
        }

        if (_isAuthorized && settings.AutoConnectOnStart)
        {
            try
            {
                await _mountService.MountAsync(settings, password);
            }
            catch (Exception ex)
            {
                _trayIcon?.ShowBalloonTip(4000, "AuraCloud", ex.Message, WinForms.ToolTipIcon.Warning);
            }
        }
    }

    private void OnAuthStateChanged(bool authorized)
    {
        _isAuthorized = authorized;
        if (authorized)
        {
            _offlineMirrorService?.ReloadWatchers();
            _offlineMirrorService?.TriggerPullAll();
        }
        else
        {
            _offlineMirrorService?.StopAllWatchers();
        }
        Dispatcher.Invoke(() =>
        {
            ApplyTrayAuthState();
            _mainWindow?.SetAuthorizedState(authorized);
        });
    }

    private void ApplyTrayAuthState()
    {
        if (_toggleItem is not null)
            _toggleItem.Visible = _isAuthorized;
        if (_openDriveItem is not null)
            _openDriveItem.Visible = _isAuthorized;
        if (_downloadsItem is not null)
            _downloadsItem.Visible = _isAuthorized;
        if (_passwordsItem is not null)
            _passwordsItem.Visible = _isAuthorized || (_vaultService?.HasLocalCache ?? false);
        if (_quickPassItem is not null)
            _quickPassItem.Visible = _isAuthorized || (_vaultService?.HasLocalCache ?? false);

        if (!_isAuthorized)
        {
            if (_statusItem is not null)
                _statusItem.Text = "Статус: Требуется авторизация";
            if (_trayIcon is not null)
                _trayIcon.Text = "AuraCloud — Требуется вход";
        }
        else if (!_mountService.IsMounted)
        {
            if (_statusItem is not null)
                _statusItem.Text = "Статус: Отключено";
            if (_trayIcon is not null)
                _trayIcon.Text = "AuraCloud — Отключено";
        }
    }

    private void StartShowWindowListener()
    {
        var thread = new Thread(() =>
        {
            while (!_isExiting && _showEvent is not null)
            {
                if (_showEvent.WaitOne(500))
                {
                    Dispatcher.Invoke(ShowMainWindow);
                }
            }
        })
        {
            IsBackground = true
        };
        thread.Start();
    }

    private void InitializeTrayIcon()
    {
        Icon? icon = null;
        try
        {
            var uri = new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute);
            var streamInfo = GetResourceStream(uri);
            if (streamInfo is not null)
                icon = new Icon(streamInfo.Stream);
        }
        catch
        {
            icon = SystemIcons.Application;
        }

        _statusItem = new WinForms.ToolStripMenuItem("Статус: Отключено") { Enabled = false };
        _toggleItem = new WinForms.ToolStripMenuItem("Подключить диск", null, async (_, _) => await ToggleMountFromTrayAsync());
        _openDriveItem = new WinForms.ToolStripMenuItem("Открыть диск в Проводнике", null, (_, _) => OpenMountedDrive()) { Enabled = false };
        _downloadsItem = new WinForms.ToolStripMenuItem("Загрузки", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            _mainWindow?.SelectDownloadsTab();
        }));
        _passwordsItem = new WinForms.ToolStripMenuItem("Менеджер паролей", null, (_, _) => Dispatcher.Invoke(() =>
        {
            ShowMainWindow();
            _mainWindow?.SelectPasswordsTab();
        }));
        _quickPassItem = new WinForms.ToolStripMenuItem("Быстрая вставка пароля (Ctrl+Alt+P)", null, (_, _) => Dispatcher.Invoke(OpenQuickPicker));
        var openWebItem = new WinForms.ToolStripMenuItem("Открыть веб-портал", null, (_, _) => OpenWebPortal());
        var settingsItem = new WinForms.ToolStripMenuItem("Открыть AuraCloud", null, (_, _) => ShowMainWindow());
        var exitItem = new WinForms.ToolStripMenuItem("Выход", null, (_, _) => RequestAppExit());

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(_openDriveItem);
        menu.Items.Add(_downloadsItem);
        menu.Items.Add(_quickPassItem);
        menu.Items.Add(_passwordsItem);
        menu.Items.Add(openWebItem);
        menu.Items.Add(settingsItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "AuraCloud — Отключено",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
    }

    private void OnMountStateChanged(ConnectionState state, string message)
    {
        Dispatcher.Invoke(() =>
        {
            if (!_isAuthorized)
            {
                ApplyTrayAuthState();
                return;
            }

            if (_statusItem is not null)
                _statusItem.Text = $"Статус: {message}";

            if (_toggleItem is not null)
            {
                _toggleItem.Enabled = state != ConnectionState.Connecting;
                _toggleItem.Text = state == ConnectionState.Connected ? "Отключить диск" : "Подключить диск";
            }

            if (_openDriveItem is not null)
                _openDriveItem.Enabled = state == ConnectionState.Connected && !string.IsNullOrEmpty(_mountService.MountedDrive);

            if (_trayIcon is not null)
            {
                var trayText = $"AuraCloud — {message}";
                _trayIcon.Text = trayText.Length > 63 ? trayText[..63] : trayText;
            }
        });
    }

    private async Task ToggleMountFromTrayAsync()
    {
        if (_mountService.IsMounted)
        {
            await _mountService.UnmountAsync();
            return;
        }

        var settings = _store.LoadSettings();
        var password = _store.LoadPassword();
        if (string.IsNullOrWhiteSpace(settings.Username) || string.IsNullOrWhiteSpace(password))
        {
            ShowMainWindow();
            _trayIcon?.ShowBalloonTip(3500, "AuraCloud", "Укажите подключение и пароль в окне программы.", WinForms.ToolTipIcon.Info);
            return;
        }

        try
        {
            await _mountService.MountAsync(settings, password);
        }
        catch (Exception ex)
        {
            _trayIcon?.ShowBalloonTip(4000, "AuraCloud", ex.Message, WinForms.ToolTipIcon.Error);
            ShowMainWindow();
        }
    }

    private void OpenMountedDrive()
    {
        var drive = _mountService.MountedDrive;
        if (string.IsNullOrEmpty(drive)) return;

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"{drive}\\",
            UseShellExecute = true
        });
    }

    private async void OpenWebPortal()
    {
        var settings = _store.LoadSettings();
        var url = await RcloneMountService.ResolveEffectiveApiUrlAsync(settings);
        if (string.IsNullOrWhiteSpace(url))
        {
            ShowMainWindow();
            return;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = url,
            UseShellExecute = true
        });
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
            _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
        _mainWindow.RefreshUiFromState();
    }

    private void RequestAppExit()
    {
        PerformCleanShutdown();
        Shutdown();
    }

    private void PerformCleanShutdown()
    {
        if (_isExiting) return;
        _isExiting = true;

        _ipcCts?.Cancel();
        _ipcCts?.Dispose();
        _ipcCts = null;

        _downloadManager?.Dispose();
        _downloadManager = null;

        _hotkeyService?.Dispose();
        _hotkeyService = null;

        _vaultService?.Dispose();
        _vaultService = null;

        _offlineMirrorService?.Dispose();
        _offlineMirrorService = null;

        _mountService.ForceUnmountSync();
        _mountService.Dispose();
        _apiClient.Dispose();

        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _showEvent?.Dispose();
        _showEvent = null;

        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    private void OnDownloadsChanged()
    {
        var active = _downloadManager?.GetActiveCount() ?? 0;
        Dispatcher.Invoke(() =>
        {
            if (_downloadsItem is not null)
                _downloadsItem.Text = active > 0 ? $"Загрузки ({active})" : "Загрузки";
        });
    }

    private static string? ParseDownloadArg(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--download", StringComparison.OrdinalIgnoreCase))
                return args[i + 1];
        }
        return null;
    }

    private static void TrySendDownloadToRunningInstance(string path)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", DownloadPipeName, PipeDirection.Out);
            client.Connect(1500);
            using var writer = new StreamWriter(client, Encoding.UTF8);
            writer.WriteLine(path);
            writer.Flush();
        }
        catch
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existingEvent))
            {
                existingEvent.Set();
                existingEvent.Dispose();
            }
        }
    }

    private void StartDownloadPipeServer()
    {
        _ipcCts = new CancellationTokenSource();
        var ct = _ipcCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested && !_isExiting)
            {
                try
                {
                    using var server = new NamedPipeServerStream(DownloadPipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var path = await reader.ReadLineAsync(ct);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        Dispatcher.Invoke(() => HandleExternalDownloadRequest(path));
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(300, ct);
                }
            }
        }, ct);
    }

    private void HandleExternalDownloadRequest(string path)
    {
        ShowMainWindow();
        _mainWindow?.HandleExternalDownload(path);
    }

    private void ApplyGlobalHotkeySettings(AppSettings settings)
    {
        if (_hotkeyService is null) return;
        if (settings.GlobalHotkeyEnabled)
            _hotkeyService.TryRegister(settings.GlobalHotkeyGesture);
        else
            _hotkeyService.Unregister();
    }

    private void OpenQuickPicker()
    {
        if (_vaultService is null) return;
        if (_quickPassWindow is { IsVisible: true })
        {
            _quickPassWindow.Activate();
            return;
        }

        var ctx = WindowContextService.CaptureForeground();
        _quickPassWindow = new QuickPassWindow(
            _vaultService,
            ctx,
            msg => _trayIcon?.ShowBalloonTip(2500, "AuraCloud", msg, WinForms.ToolTipIcon.Info));
        _quickPassWindow.Closed += (_, _) => _quickPassWindow = null;
        _quickPassWindow.Show();
        _quickPassWindow.Activate();
    }
}
