using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using AuraCloud.Models;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;

namespace AuraCloud.ServerManager;

public partial class MainWindow : Window
{
    private readonly ServerMonitorService _monitor;
    private readonly Action<bool, string> _trayUpdater;
    private readonly DispatcherTimer _timer;
    private UiPrefs _prefs;
    private bool _init = true;
    private string _lastVersion = "1.0.0";
    private string _currentRelPath = "/";
    private List<ServerUserItem> _lastUsers = new();

    public MainWindow(ServerMonitorService monitor, Action<bool, string> trayUpdater)
    {
        Resources.Add("BoolToVis", new BooleanToVisibilityConverter());
        Resources.Add("StatusBtnLabel", new StatusButtonConverter());

        InitializeComponent();
        _monitor = monitor;
        _trayUpdater = trayUpdater;
        _prefs = ServerMonitorService.LoadUiPrefs();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowTitleBar(this, ThemeService.ResolveIsDark(_prefs.Theme));
        };

        ThemeCombo.SelectedIndex = (int)_prefs.Theme;
        StartupToggle.IsChecked = ServerMonitorService.IsStartupEnabled();
        ElevationBanner.Visibility = ServerMonitorService.IsElevated() ? Visibility.Collapsed : Visibility.Visible;

        Closing += OnClosing;
        _init = false;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();

        _ = RefreshAsync();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (PanelOverview is null) return;
        PanelOverview.Visibility = NavOverviewBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelFiles.Visibility = NavFilesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelShares.Visibility = NavSharesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelUsers.Visibility = NavUsersBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelConnections.Visibility = NavConnsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelLogs.Visibility = NavLogsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavFilesBtn.IsChecked == true)
            RefreshFiles();
    }

    private async void OnManualRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        try
        {
            var snap = await _monitor.CollectAsync();
            _lastVersion = snap.ServerVersion == "—" ? "1.0.0" : snap.ServerVersion;

            var allOk = snap.PortalHealthy && snap.SftpGoHealthy && snap.CaddyRunning;
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, allOk ? "SuccessBrush" : "WarningBrush");
            SidebarStatusText.Text = allOk ? "Сервер работает" : "Требует внимания";
            SidebarSubText.Text = $"v{_lastVersion} • {snap.UpdatedAt:HH:mm:ss}";
            _trayUpdater(allOk, allOk
                ? $"Работает (юзеров: {snap.Users.Count}, онлайн: {snap.Connections.Count})"
                : "Часть служб не запущена");

            if (!string.IsNullOrWhiteSpace(snap.Warning))
            {
                WarningBanner.Visibility = Visibility.Visible;
                WarningBannerText.Text = snap.Warning;
            }
            else
            {
                WarningBanner.Visibility = Visibility.Collapsed;
            }

            ServicesList.ItemsSource = snap.Services;

            if (snap.DiskTotalBytes > 0)
            {
                var used = snap.DiskTotalBytes - snap.DiskFreeBytes;
                DiskProgress.Value = Math.Clamp((double)used / snap.DiskTotalBytes * 100.0, 0, 100);
                DiskUsageText.Text = $"{_monitor.Config.StorageRoot} • занято {ServerMonitorService.FormatBytes(used)} из {ServerMonitorService.FormatBytes(snap.DiskTotalBytes)} (свободно {ServerMonitorService.FormatBytes(snap.DiskFreeBytes)})";
            }
            else
            {
                DiskUsageText.Text = $"Папка хранилища: {_monitor.Config.StorageRoot}";
            }

            EndpointWebText.Text = string.IsNullOrWhiteSpace(_monitor.Config.PublicWebUrl) ? _monitor.Config.ListenUrl : _monitor.Config.PublicWebUrl;
            EndpointDavText.Text = string.IsNullOrWhiteSpace(_monitor.Config.PublicWebDavUrl) ? "—" : _monitor.Config.PublicWebDavUrl;
            EndpointSftpText.Text = string.IsNullOrWhiteSpace(_monitor.Config.PublicSftpHost)
                ? $"0.0.0.0:{_monitor.Config.PublicSftpPort}"
                : $"{_monitor.Config.PublicSftpHost}:{_monitor.Config.PublicSftpPort}";
            EndpointLanText.Text = string.IsNullOrWhiteSpace(snap.LanHost)
                ? "не определён"
                : $"http://{snap.LanHost}:{new Uri(_monitor.Config.ListenUrl).Port}  |  SFTP {snap.LanHost}:{_monitor.Config.PublicSftpPort}";

            ConnsHeader.Text = $"Активные подключения ({snap.Connections.Count})";
            ConnectionsList.ItemsSource = snap.Connections;
            NoConnsText.Visibility = snap.Connections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            BansHeader.Text = $"Заблокированные IP (Defender: {snap.DefenderBans.Count})";
            BansList.ItemsSource = snap.DefenderBans;
            NoBansText.Visibility = snap.DefenderBans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            _lastUsers = snap.Users;
            UsersList.ItemsSource = snap.Users;
            NoUsersText.Visibility = snap.Users.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // Keep ShareUserCombo populated cleanly without resetting user selection
            var prevUser = ShareUserCombo.SelectedItem as string;
            var userNames = snap.Users.Select(u => u.Username).ToList();
            if (!userNames.SequenceEqual(ShareUserCombo.Items.OfType<string>()))
            {
                ShareUserCombo.ItemsSource = userNames;
                if (!string.IsNullOrEmpty(prevUser) && userNames.Contains(prevUser))
                    ShareUserCombo.SelectedItem = prevUser;
                else if (userNames.Count > 0)
                    ShareUserCombo.SelectedIndex = 0;
            }

            SharesHeader.Text = $"Активные ссылки ({snap.Shares.Count})";
            SharesList.ItemsSource = snap.Shares;
            NoSharesText.Visibility = snap.Shares.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            ServerUpdateVerText.Text = $"Версия сервера: v{_lastVersion}";

            if (!string.IsNullOrEmpty(snap.LogTail) && LogBox.Text != snap.LogTail)
            {
                LogBox.Text = snap.LogTail;
                LogBox.ScrollToEnd();
            }
        }
        catch (Exception ex)
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = ex.Message;
        }
    }

    private void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        var url = string.IsNullOrWhiteSpace(_monitor.Config.PublicWebUrl) ? _monitor.Config.ListenUrl : _monitor.Config.PublicWebUrl;
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void OnOpenStorageClick(object sender, RoutedEventArgs e)
    {
        var dir = _monitor.Config.StorageRoot;
        if (Directory.Exists(dir))
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = dir, UseShellExecute = true });
    }

    private void OnElevateClick(object sender, RoutedEventArgs e)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = exe, UseShellExecute = true, Verb = "runas" });
            System.Windows.Application.Current.Shutdown();
        }
        catch { }
    }

    private async void OnStartServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "start");
    private async void OnStopServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "stop");
    private async void OnRestartServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "restart");

    private async Task RunServiceAction(object sender, string action)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string svcName }) return;
        try
        {
            await _monitor.ControlServiceAsync(svcName, action);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = $"Ошибка управления службой {svcName}: {ex.Message}";
        }
    }

    private async void OnUnbanIpClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: string idOrIp }) return;
        try
        {
            await _monitor.UnbanIpAsync(idOrIp);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = ex.Message;
        }
    }

    private void OnQuickConnectClick(object sender, RoutedEventArgs e)
    {
        var uname = _lastUsers.FirstOrDefault(u => u.IsPortalAdmin)?.Username
            ?? _lastUsers.FirstOrDefault()?.Username
            ?? "codece";
        ShowConnectDeviceWindow(uname);
    }

    private void OnConnectUserDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ServerUserItem user })
            ShowConnectDeviceWindow(user.Username);
    }

    private void ShowConnectDeviceWindow(string username)
    {
        var dlg = new ConnectDeviceWindow(_monitor, username) { Owner = this };
        ThemeService.Apply(_prefs.Theme, dlg);
        dlg.ShowDialog();
    }

    // --- Files ---
    private void RefreshFiles()
    {
        FilesErrorBanner.Visibility = Visibility.Collapsed;
        try
        {
            var (normRel, entries) = _monitor.ListStorageEntries(_currentRelPath);
            _currentRelPath = normRel;
            FilesPathSubtitle.Text = normRel == "/" ? $"{_monitor.Config.StorageRoot} (/)" : $"{_monitor.Config.StorageRoot} ({normRel})";
            FilesList.ItemsSource = entries;
            NoFilesText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesRefreshClick(object sender, RoutedEventArgs e) => RefreshFiles();

    private void OnFilesUpClick(object sender, RoutedEventArgs e)
    {
        if (_currentRelPath == "/") return;
        var trimmed = _currentRelPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        _currentRelPath = idx <= 0 ? "/" : trimmed[..idx];
        RefreshFiles();
    }

    private void OnFilesNewFolderClick(object sender, RoutedEventArgs e)
    {
        NewFolderNameBox.Text = "";
        NewFolderBar.Visibility = Visibility.Visible;
        NewFolderNameBox.Focus();
    }

    private void OnCreateFolderCancelClick(object sender, RoutedEventArgs e) =>
        NewFolderBar.Visibility = Visibility.Collapsed;

    private void OnCreateFolderConfirmClick(object sender, RoutedEventArgs e)
    {
        try
        {
            _monitor.CreateStorageFolder(_currentRelPath, NewFolderNameBox.Text);
            NewFolderBar.Visibility = Visibility.Collapsed;
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesUploadClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Выберите файлы для добавления в облако" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _monitor.CopyFilesToStorage(_currentRelPath, dlg.FileNames);
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnOpenCurrentFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _monitor.ResolveSafeStoragePath(_currentRelPath);
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = path, UseShellExecute = true });
        }
        catch { }
    }

    private void OnFileOpenClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: StorageEntryItem item } && item.IsDir)
        {
            _currentRelPath = item.VirtualPath;
            RefreshFiles();
        }
    }

    private void OnFileShareClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: StorageEntryItem item }) return;
        SharePathBox.Text = item.VirtualPath;
        ShareNameBox.Text = item.Name;
        SharesFeedbackText.Text = "";
        NavSharesBtn.IsChecked = true;
    }

    private void OnFileDeleteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: StorageEntryItem item }) return;
        var res = System.Windows.MessageBox.Show(
            this,
            $"Удалить «{item.Name}» с диска сервера?",
            "Подтверждение удаления",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            _monitor.DeleteStorageEntry(item.FullPath);
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    // --- Shares ---
    private async void OnCreateShareClick(object sender, RoutedEventArgs e)
    {
        SharesFeedbackText.Text = "";
        var uname = ShareUserCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(uname))
        {
            SharesFeedbackText.Text = "Сначала дождитесь загрузки списка пользователей.";
            return;
        }

        var hours = ShareExpiryCombo.SelectedItem is ComboBoxItem { Tag: string hs } && int.TryParse(hs, out var h) ? h : 0;
        var allowWrite = ShareScopeCombo.SelectedItem is ComboBoxItem { Tag: string sc } && sc == "write";

        try
        {
            await _monitor.CreateShareAsync(uname, ShareNameBox.Text, SharePathBox.Text, hours, allowWrite);
            SharesFeedbackText.Text = "Общая ссылка создана.";
            ShareNameBox.Text = "";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            SharesFeedbackText.Text = $"Ошибка: {ex.Message}";
        }
    }

    private void OnCopyShareUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ShareLinkItem item })
        {
            System.Windows.Clipboard.SetText(item.ShareUrl);
            SharesFeedbackText.Text = $"Ссылка «{item.Name}» скопирована.";
        }
    }

    private void OnOpenShareUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ShareLinkItem item })
            Process.Start(new ProcessStartInfo { FileName = item.ShareUrl, UseShellExecute = true });
    }

    private async void OnRevokeShareClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ShareLinkItem item }) return;
        try
        {
            await _monitor.ExpireShareAsync(item);
            SharesFeedbackText.Text = $"Ссылка «{item.Name}» отозвана.";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            SharesFeedbackText.Text = $"Ошибка: {ex.Message}";
        }
    }

    private async void OnAddUserClick(object sender, RoutedEventArgs e)
    {
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var dlg = new UserEditorWindow(_monitor, null, ThemeService.ResolveIsDark(_prefs.Theme)) { Owner = this };
        if (dlg.ShowDialog() == true)
            await RefreshAsync();
    }

    private async void OnEditUserClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ServerUserItem user }) return;
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var dlg = new UserEditorWindow(_monitor, user, ThemeService.ResolveIsDark(_prefs.Theme)) { Owner = this };
        if (dlg.ShowDialog() == true)
            await RefreshAsync();
    }

    private async void OnToggleUserClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ServerUserItem user }) return;
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        try
        {
            await _monitor.ToggleUserStatusAsync(user.Username, user.Status);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            UsersErrorBanner.Visibility = Visibility.Visible;
            UsersErrorText.Text = ex.Message;
        }
    }

    private async void OnDeleteUserClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ServerUserItem user }) return;
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var res = System.Windows.MessageBox.Show(
            this,
            $"Удалить учётную запись «{user.Username}»? Файлы на диске не удаляются.",
            "Подтверждение удаления",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            await _monitor.DeleteUserAsync(user.Username);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            UsersErrorBanner.Visibility = Visibility.Visible;
            UsersErrorText.Text = ex.Message;
        }
    }

    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CheckServerUpdateBtn.IsEnabled = false;
        ServerUpdateMsgText.Text = "Проверка подписи Ed25519 и релиза на GitHub...";
        try
        {
            var (avail, msg, canApply) = await _monitor.CheckServerUpdateAsync(_lastVersion);
            ServerUpdateMsgText.Text = msg;
            ApplyServerUpdateBtn.Visibility = avail && canApply ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            ServerUpdateMsgText.Text = $"Ошибка проверки: {ex.Message}";
        }
        finally
        {
            CheckServerUpdateBtn.IsEnabled = true;
        }
    }

    private void OnApplyUpdateClick(object sender, RoutedEventArgs e)
    {
        var (started, msg) = _monitor.TriggerServerUpdate();
        ServerUpdateMsgText.Text = msg;
        if (started) ApplyServerUpdateBtn.IsEnabled = false;
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_init) return;
        _prefs.Theme = ThemeCombo.SelectedIndex switch
        {
            1 => ThemePreference.Light,
            2 => ThemePreference.System,
            _ => ThemePreference.Dark
        };
        ServerMonitorService.SaveUiPrefs(_prefs);
        ThemeService.Apply(_prefs.Theme, this);
    }

    private void OnStartupChanged(object sender, RoutedEventArgs e)
    {
        if (_init) return;
        ServerMonitorService.SetStartupEnabled(StartupToggle.IsChecked == true);
    }

    private sealed class StatusButtonConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value is int st && st == 1 ? "Отключить" : "Включить";

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
