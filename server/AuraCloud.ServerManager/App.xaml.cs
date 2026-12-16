using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Windows;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;
using WinForms = System.Windows.Forms;

namespace AuraCloud.ServerManager;

public partial class App : System.Windows.Application
{
    private const string MutexName = "AuraCloudServerUI_SingleInstance_Mutex";
    private const string ShowEventName = "AuraCloudServerUI_ShowWindow_Event";

    private Mutex? _mutex;
    private EventWaitHandle? _showEvent;
    private WinForms.NotifyIcon? _trayIcon;
    private WinForms.ToolStripMenuItem? _statusItem;
    private ServerMonitorService? _monitor;
    private MainWindow? _mainWindow;
    private bool _isExiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, MutexName, out var createdNew);
        if (!createdNew)
        {
            if (EventWaitHandle.TryOpenExisting(ShowEventName, out var ev))
            {
                ev.Set();
                ev.Dispose();
            }
            Shutdown();
            return;
        }

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        StartShowListener();

        string? configArg = null;
        for (int i = 0; i < e.Args.Length - 1; i++)
        {
            if (e.Args[i] == "--config") configArg = e.Args[i + 1];
        }

        var prefs = ServerMonitorService.LoadUiPrefs();
        ThemeService.Apply(prefs.Theme);

        _monitor = new ServerMonitorService(configArg);
        _mainWindow = new MainWindow(_monitor, UpdateTrayStatus);
        InitializeTray();

        if (!e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase)))
        {
            ShowMainWindow();
        }
    }

    private void StartShowListener()
    {
        var t = new Thread(() =>
        {
            while (!_isExiting && _showEvent is not null)
            {
                if (_showEvent.WaitOne(500))
                    Dispatcher.Invoke(ShowMainWindow);
            }
        })
        { IsBackground = true };
        t.Start();
    }

    private void InitializeTray()
    {
        Icon? icon = null;
        try
        {
            var streamInfo = GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico", UriKind.Absolute));
            if (streamInfo is not null) icon = new Icon(streamInfo.Stream);
        }
        catch { }

        _statusItem = new WinForms.ToolStripMenuItem("Статус: проверка...") { Enabled = false };
        var openUi = new WinForms.ToolStripMenuItem("Открыть панель сервера", null, (_, _) => ShowMainWindow());
        var openWeb = new WinForms.ToolStripMenuItem("Открыть веб-портал", null, (_, _) => OpenWeb());
        var openStorage = new WinForms.ToolStripMenuItem("Открыть папку хранилища", null, (_, _) => OpenStorage());
        var restartSvc = new WinForms.ToolStripMenuItem("Перезапустить службы", null, async (_, _) => await RestartAllServicesAsync());
        var exitItem = new WinForms.ToolStripMenuItem("Выход", null, (_, _) => ExitApp());

        var menu = new WinForms.ContextMenuStrip();
        menu.Items.Add(_statusItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(openUi);
        menu.Items.Add(openWeb);
        menu.Items.Add(openStorage);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(restartSvc);
        menu.Items.Add(exitItem);

        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = icon ?? SystemIcons.Application,
            Text = "AuraCloud Server — Монитор",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowMainWindow);
    }

    private void UpdateTrayStatus(bool allOk, string summary)
    {
        if (_statusItem is not null)
            _statusItem.Text = $"Статус: {summary}";
        if (_trayIcon is not null)
        {
            var text = $"AuraCloud Server — {summary}";
            _trayIcon.Text = text.Length > 63 ? text[..63] : text;
        }
    }

    private void OpenWeb()
    {
        var url = _monitor?.Config.PublicWebUrl;
        if (string.IsNullOrWhiteSpace(url)) url = _monitor?.Config.ListenUrl;
        if (!string.IsNullOrWhiteSpace(url))
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void OpenStorage()
    {
        var dir = _monitor?.Config.StorageRoot;
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = dir, UseShellExecute = true });
    }

    private async Task RestartAllServicesAsync()
    {
        if (_monitor is null) return;
        try
        {
            await _monitor.ControlServiceAsync("SFTPGo", "restart");
            await _monitor.ControlServiceAsync(_monitor.Config.ServiceName, "restart");
            _trayIcon?.ShowBalloonTip(3000, "AuraCloud Server", "Службы перезапущены", WinForms.ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            _trayIcon?.ShowBalloonTip(4000, "AuraCloud Server", ex.Message, WinForms.ToolTipIcon.Error);
        }
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible) _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized) _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    private void ExitApp()
    {
        _isExiting = true;
        if (_trayIcon is not null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _monitor?.Dispose();
        _showEvent?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        Shutdown();
    }
}
