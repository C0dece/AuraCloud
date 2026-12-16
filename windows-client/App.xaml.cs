using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using AuraCloud.Models;
using AuraCloud.Services;
using WinForms = System.Windows.Forms;

namespace AuraCloud;

public partial class App : System.Windows.Application
{
    private const string MutexName = "AuraCloud_SingleInstance_Mutex";
    private const string ShowEventName = "AuraCloud_ShowWindow_Event";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _statusItem;
    private WinForms.ToolStripMenuItem? _toggleItem;
    private WinForms.ToolStripMenuItem? _openDriveItem;

    private readonly SettingsAndSecrets _store = new();
    private readonly AuraCloudApiClient _apiClient = new();
    private readonly RcloneMountService _mountService = new();
    private MainWindow? _mainWindow;
    private bool _isExiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var noMutex = e.Args.Contains("--no-mutex");
        if (!noMutex)
        {
            _instanceMutex = new Mutex(true, MutexName, out var createdNew);
            if (!createdNew)
            {
                if (EventWaitHandle.TryOpenExisting(ShowEventName, out var existingEvent))
                {
                    existingEvent.Set();
                    existingEvent.Dispose();
                }
                Shutdown();
                return;
            }

            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            StartShowWindowListener();
        }

        SessionEnding += (_, _) => PerformCleanShutdown();

        var settings = _store.LoadSettings();
        ThemeService.Apply(settings.Theme);

        _mainWindow = new MainWindow(_store, _apiClient, _mountService, RequestAppExit);
        InitializeTrayIcon();
        _mountService.StateChanged += OnMountStateChanged;

        var startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            ShowMainWindow();
        }

        var password = _store.LoadPassword();
        if (!noMutex && settings.AutoConnectOnStart && !string.IsNullOrWhiteSpace(settings.Username) && !string.IsNullOrWhiteSpace(password))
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
        var openWebItem = new WinForms.ToolStripMenuItem("Открыть веб-портал", null, (_, _) => OpenWebPortal());
        var settingsItem = new WinForms.ToolStripMenuItem("Открыть AuraCloud", null, (_, _) => ShowMainWindow());
        var exitItem = new WinForms.ToolStripMenuItem("Выход", null, (_, _) => RequestAppExit());

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(_toggleItem);
        menu.Items.Add(_openDriveItem);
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
}
