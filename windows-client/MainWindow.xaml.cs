using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AuraCloud.Models;
using AuraCloud.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;

namespace AuraCloud;

public partial class MainWindow : Window
{
    private readonly SettingsAndSecrets _store;
    private readonly AuraCloudApiClient _apiClient;
    private readonly RcloneMountService _mountService;
    private readonly DownloadManagerService _downloadManager;
    private readonly VaultSyncService _vaultService;
    private readonly OfflineMirrorService _offlineMirrorService;
    private readonly Action _openQuickPicker;
    private readonly Action<AppSettings> _applyHotkeySettings;
    private readonly ClientUpdateService _updateService = new();
    private readonly Action _exitAction;
    private readonly Action<bool> _onAuthChanged;
    private readonly Dictionary<string, DownloadRowRefs> _downloadRows = new();

    private AppSettings _settings;
    private ClientUpdateInfo? _pendingUpdate;
    private bool _initializing = true;
    private bool _busy;
    private bool _isAuthorized;

    public MainWindow(
        SettingsAndSecrets store,
        AuraCloudApiClient apiClient,
        RcloneMountService mountService,
        DownloadManagerService downloadManager,
        VaultSyncService vaultService,
        OfflineMirrorService offlineMirrorService,
        Action openQuickPicker,
        Action<AppSettings> applyHotkeySettings,
        Action exitAction,
        Action<bool> onAuthChanged,
        bool initialAuthorized)
    {
        InitializeComponent();
        _store = store;
        _apiClient = apiClient;
        _mountService = mountService;
        _downloadManager = downloadManager;
        _vaultService = vaultService;
        _offlineMirrorService = offlineMirrorService;
        _openQuickPicker = openQuickPicker;
        _applyHotkeySettings = applyHotkeySettings;
        _exitAction = exitAction;
        _onAuthChanged = onAuthChanged;
        _isAuthorized = initialAuthorized;
        _settings = _store.LoadSettings();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowTitleBar(this, ThemeService.ResolveIsDark(_settings.Theme));
        };

        _mountService.StateChanged += (_, msg) => Dispatcher.Invoke(() => UpdateStatusVisuals(msg));
        _downloadManager.TasksChanged += () => Dispatcher.Invoke(RefreshDownloadsUi);
        _offlineMirrorService.StatusChanged += () => Dispatcher.Invoke(RefreshOfflineUi);
        Activated += (_, _) =>
        {
            if (_isAuthorized || _vaultService.HasLocalCache)
                _ = _vaultService.SyncNowAsync();
        };
        Closing += OnWindowClosing;

        LoadFormValues();
        PasswordsControl.Initialize(_vaultService, _openQuickPicker);
        RefreshEnvironmentBanner();
        RefreshDriveOptions();
        SetAuthorizedState(_isAuthorized);
        RefreshDownloadsUi();
        RefreshOfflineUi();
        RefreshVfsCacheUsage();
        SidebarVersionText.Text = $"v{ClientUpdateService.CurrentVersion}";
        UpdateVersionText.Text = $"Текущая версия: v{ClientUpdateService.CurrentVersion}";
        UpdateRepoText.Text = $"Источник: {_settings.GithubRepo} (канал {_settings.UpdateChannel})";
        _initializing = false;
    }

    public void SetAuthorizedState(bool authorized)
    {
        _isAuthorized = authorized;
        NavDriveBtn.Visibility = authorized ? Visibility.Visible : Visibility.Collapsed;
        NavDownloadsBtn.Visibility = authorized ? Visibility.Visible : Visibility.Collapsed;
        NavOfflineBtn.Visibility = authorized ? Visibility.Visible : Visibility.Collapsed;
        NavPasswordsBtn.Visibility = (authorized || _vaultService.HasLocalCache) ? Visibility.Visible : Visibility.Collapsed;
        LogoutBtn.Visibility = authorized ? Visibility.Visible : Visibility.Collapsed;

        if (!authorized)
        {
            if (string.IsNullOrEmpty(_store.LoadPassword()))
                PasswordBox.Password = string.Empty;
            if (NavDriveBtn.IsChecked == true || PanelDrive.Visibility == Visibility.Visible ||
                NavDownloadsBtn.IsChecked == true || PanelDownloads.Visibility == Visibility.Visible ||
                NavOfflineBtn.IsChecked == true || PanelOffline.Visibility == Visibility.Visible ||
                (!_vaultService.HasLocalCache && (NavPasswordsBtn.IsChecked == true || PanelPasswords.Visibility == Visibility.Visible)))
                NavConnectBtn.IsChecked = true;
            PanelDrive.Visibility = Visibility.Collapsed;
            PanelDownloads.Visibility = Visibility.Collapsed;
            PanelOffline.Visibility = Visibility.Collapsed;
            if (!_vaultService.HasLocalCache)
                PanelPasswords.Visibility = Visibility.Collapsed;
            PanelConnect.Visibility = NavConnectBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextMutedBrush");
            SidebarStatusText.Text = "Требуется вход";
            return;
        }

        UpdateStatusVisuals(null);
    }

    public void SelectDownloadsTab()
    {
        if (!_isAuthorized) return;
        NavDownloadsBtn.IsChecked = true;
        RefreshDownloadsUi();
    }

    public void SelectPasswordsTab()
    {
        if (!_isAuthorized && !_vaultService.HasLocalCache) return;
        NavPasswordsBtn.IsChecked = true;
        PasswordsControl.RefreshState();
    }

    public void HandleExternalDownload(string localPath)
    {
        if (!_isAuthorized)
        {
            ShowDownloadNotice("Сначала войдите в аккаунт во вкладке «Подключение».");
            return;
        }

        SelectDownloadsTab();
        EnqueueLocalMountPaths(new[] { localPath });
    }

    public void RefreshUiFromState()
    {
        RefreshEnvironmentBanner();
        RefreshDriveOptions();
        SetAuthorizedState(_isAuthorized);
        RefreshVfsCacheUsage();
        RefreshDownloadsUi();
        if (_isAuthorized)
            _ = RefreshStorageStatsAsync();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (PanelDrive is null) return;
        PanelDrive.Visibility = NavDriveBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelDownloads.Visibility = NavDownloadsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelOffline.Visibility = NavOfflineBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelPasswords.Visibility = NavPasswordsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelConnect.Visibility = NavConnectBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = NavSettingsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelUpdates.Visibility = NavUpdatesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        if (NavSettingsBtn.IsChecked == true)
            RefreshVfsCacheUsage();
        if (NavDownloadsBtn.IsChecked == true)
            RefreshDownloadsUi();
        if (NavOfflineBtn.IsChecked == true)
            RefreshOfflineUi();
        if (NavPasswordsBtn.IsChecked == true)
        {
            PasswordsControl.RefreshState();
            _ = _vaultService.SyncNowAsync();
        }
    }

    private void LoadFormValues()
    {
        _settings = _store.LoadSettings();
        PortalUrlBox.Text = _settings.CloudApiUrl;
        ProtocolCombo.SelectedIndex = _settings.Protocol == MountProtocol.WebDav ? 1 : 0;
        SftpHostBox.Text = _settings.SftpHost;
        LanHostBox.Text = _settings.LanHost;
        SftpPortBox.Text = _settings.SftpPort.ToString();
        WebDavUrlBox.Text = _settings.WebDavUrl;
        UsernameBox.Text = _settings.Username;
        PasswordBox.Password = _store.LoadPassword();

        ThemeCombo.SelectedIndex = (int)_settings.Theme;
        StartupToggle.IsChecked = SettingsAndSecrets.IsStartupEnabled();
        AutoConnectToggle.IsChecked = _settings.AutoConnectOnStart;
        PreferLanToggle.IsChecked = _settings.PreferLan;
        ContextMenuToggle.IsChecked = _settings.ExplorerContextMenuEnabled;
        GlobalHotkeyToggle.IsChecked = _settings.GlobalHotkeyEnabled;
        VfsModeCombo.SelectedIndex = _settings.VfsCacheMode == "writes" ? 1 : 0;
        SelectVfsCacheSize(_settings.VfsCacheMaxSizeGb);
        var cacheVis = _settings.VfsCacheMode == "writes" ? Visibility.Collapsed : Visibility.Visible;
        VfsCacheSizePanel.Visibility = cacheVis;
        VfsCacheDirPanel.Visibility = cacheVis;

        ToggleProtocolInputs();
        UpdateEndpointSummary();
        UpdateDownloadTargetFolderLabel();
        UpdateVfsCacheDirLabel();
    }

    private void ToggleProtocolInputs()
    {
        var isSftp = ProtocolCombo.SelectedIndex == 0;
        SftpHostPanel.Visibility = isSftp ? Visibility.Visible : Visibility.Collapsed;
        SftpPortPanel.Visibility = isSftp ? Visibility.Visible : Visibility.Collapsed;
        WebDavUrlPanel.Visibility = isSftp ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateEndpointSummary()
    {
        if (!string.IsNullOrEmpty(_mountService.ActiveRouteLabel) && _mountService.IsMounted)
        {
            ActiveEndpointText.Text = _mountService.ActiveRouteLabel;
            return;
        }
        if (_settings.Protocol == MountProtocol.Sftp)
        {
            if (string.IsNullOrWhiteSpace(_settings.SftpHost) && string.IsNullOrWhiteSpace(_settings.LanHost))
                ActiveEndpointText.Text = "Подключение не настроено";
            else if (!string.IsNullOrWhiteSpace(_settings.LanHost) && _settings.PreferLan)
                ActiveEndpointText.Text = $"Авто (LAN {_settings.LanHost} / {_settings.SftpHost}):{_settings.SftpPort}";
            else
                ActiveEndpointText.Text = $"SFTP • {_settings.SftpHost}:{_settings.SftpPort}";
        }
        else
        {
            ActiveEndpointText.Text = string.IsNullOrWhiteSpace(_settings.WebDavUrl)
                ? "Подключение не настроено"
                : $"WebDAV • {_settings.WebDavUrl}";
        }
    }

    private void RefreshEnvironmentBanner()
    {
        var hasRclone = RcloneMountService.FindRcloneExe() is not null;
        var hasWinFsp = RcloneMountService.IsWinFspInstalled();

        if (hasRclone && hasWinFsp)
        {
            EnvCheckText.Text = "Компоненты rclone и WinFsp готовы к работе";
            EnvCheckText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
        }
        else
        {
            var missing = new List<string>();
            if (!hasRclone) missing.Add("rclone.exe");
            if (!hasWinFsp) missing.Add("WinFsp");
            EnvCheckText.Text = $"Отсутствует: {string.Join(", ", missing)}. Установите для монтирования диска.";
            EnvCheckText.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
        }
    }

    private void RefreshDriveOptions()
    {
        var prevInit = _initializing;
        _initializing = true;
        var options = RcloneMountService.GetDriveOptions(_mountService.MountedDrive);
        DriveLetterCombo.ItemsSource = options;

        var preferred = _mountService.MountedDrive ?? _settings.DriveLetter;
        var match = options.FirstOrDefault(o => string.Equals(o.Letter, preferred, StringComparison.OrdinalIgnoreCase))
            ?? options.FirstOrDefault(o => !o.IsBusy)
            ?? options.First();
        DriveLetterCombo.SelectedItem = match;
        _initializing = prevInit;
    }

    private void UpdateStatusVisuals(string? overrideMessage)
    {
        if (!_isAuthorized)
        {
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextMutedBrush");
            SidebarStatusText.Text = "Требуется вход";
            return;
        }

        var mounted = _mountService.IsMounted;
        var drive = _mountService.MountedDrive;

        if (_busy)
        {
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "WarningBrush");
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "WarningBrush");
            StatusText.Text = overrideMessage ?? "Подключение...";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            StatusBadge.SetResourceReference(Border.BackgroundProperty, "WarningBgBrush");
            SidebarStatusText.Text = "Подключение...";
            ConnectToggleBtn.IsEnabled = false;
            OpenDriveBtn.IsEnabled = false;
            DriveLetterCombo.IsEnabled = false;
            return;
        }

        UpdateEndpointSummary();
        ConnectToggleBtn.IsEnabled = true;

        if (mounted && !string.IsNullOrEmpty(drive))
        {
            var extraList = _mountService.MountedExtraDrives;
            var allDrivesLabel = extraList.Count > 0
                ? $"{drive}, {string.Join(", ", extraList.Select(e => e.Drive))}"
                : drive;
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
            StatusText.Text = $"Подключён ({allDrivesLabel})";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            StatusBadge.SetResourceReference(Border.BackgroundProperty, "SuccessBgBrush");
            SidebarStatusText.Text = extraList.Count > 0 ? $"Диски {allDrivesLabel}" : $"Диск {drive} активен";
            ConnectToggleBtn.Content = "Отключить диск";
            OpenDriveBtn.IsEnabled = true;
            DriveLetterCombo.IsEnabled = false;
            ShowError(_mountService.LastMountWarning);
        }
        else
        {
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextMutedBrush");
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "TextMutedBrush");
            StatusText.Text = "Отключено";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            StatusBadge.SetResourceReference(Border.BackgroundProperty, "BgElevatedBrush");
            SidebarStatusText.Text = "Отключено";
            ConnectToggleBtn.Content = "Подключить диск";
            OpenDriveBtn.IsEnabled = false;
            DriveLetterCombo.IsEnabled = true;
        }
    }

    private void ShowError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            ErrorBanner.Visibility = Visibility.Collapsed;
            return;
        }
        ErrorBannerText.Text = message;
        ErrorBanner.Visibility = Visibility.Visible;
    }

    private async void OnConnectToggleClick(object sender, RoutedEventArgs e)
    {
        if (_mountService.IsMounted)
        {
            _busy = true;
            UpdateStatusVisuals("Отключение диска...");
            try
            {
                await _mountService.UnmountAsync();
                ShowError(null);
            }
            finally
            {
                _busy = false;
                RefreshDriveOptions();
                UpdateStatusVisuals(null);
            }
            return;
        }

        _settings = _store.LoadSettings();
        var password = _store.LoadPassword();
        if (string.IsNullOrWhiteSpace(_settings.Username) || string.IsNullOrWhiteSpace(password))
        {
            ShowError("Укажите сервер, логин и пароль во вкладке «Подключение».");
            NavConnectBtn.IsChecked = true;
            return;
        }

        if (DriveLetterCombo.SelectedItem is DriveOption selectedDrive)
        {
            if (selectedDrive.IsBusy)
            {
                ShowError($"Буква {selectedDrive.Letter} уже занята в системе. Выберите свободную.");
                return;
            }
            _settings.DriveLetter = selectedDrive.Letter;
            _store.SaveSettings(_settings);
        }

        _busy = true;
        ShowError(null);
        UpdateStatusVisuals($"Подключение {_settings.DriveLetter}...");

        try
        {
            var apiUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(_settings);
            if (!string.IsNullOrWhiteSpace(apiUrl))
            {
                var check = await _apiClient.CheckUserAsync(apiUrl, _settings.Username, password);
                if (check.Success &&
                    !string.IsNullOrWhiteSpace(check.CanonicalUsername) &&
                    !string.Equals(_settings.Username, check.CanonicalUsername, StringComparison.Ordinal))
                {
                    _settings.Username = check.CanonicalUsername;
                    UsernameBox.Text = check.CanonicalUsername;
                    _store.SaveSettings(_settings);
                }
            }

            await _mountService.MountAsync(_settings, password);
            _ = RefreshStorageStatsAsync();
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            _busy = false;
            RefreshDriveOptions();
            UpdateStatusVisuals(null);
        }
    }

    private void OnOpenDriveClick(object sender, RoutedEventArgs e)
    {
        var drive = _mountService.MountedDrive;
        if (string.IsNullOrEmpty(drive)) return;
        Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"{drive}\\", UseShellExecute = true });
    }

    private async void OnOpenWebClick(object sender, RoutedEventArgs e)
    {
        var effectiveUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(_settings);
        if (string.IsNullOrWhiteSpace(effectiveUrl))
        {
            NavConnectBtn.IsChecked = true;
            return;
        }
        Process.Start(new ProcessStartInfo { FileName = effectiveUrl, UseShellExecute = true });
    }

    private async void OnRefreshStatsClick(object sender, RoutedEventArgs e) => await RefreshStorageStatsAsync();

    private async Task RefreshStorageStatsAsync()
    {
        RefreshStatsBtn.IsEnabled = false;
        try
        {
            var settings = _store.LoadSettings();
            var password = _store.LoadPassword();
            var stats = await _mountService.QueryStorageStatsAsync(settings, password, _apiClient);
            if (stats is null || stats.TotalBytes <= 0)
            {
                StorageUsedText.Text = "Нет данных о квоте или объёме (настройте подключение)";
                StorageSourceText.Text = "";
                StorageProgressBar.Value = 0;
                return;
            }

            var pct = Math.Clamp((double)stats.UsedBytes / stats.TotalBytes * 100.0, 0, 100);
            StorageProgressBar.Value = pct;
            StorageUsedText.Text = $"Занято {FormatBytes(stats.UsedBytes)} из {FormatBytes(stats.TotalBytes)} • свободно {FormatBytes(stats.FreeBytes)}";
            StorageSourceText.Text = stats.Source;

            RenderServerDisks(stats.Disks);
            RenderServerMounts(stats.Mounts);
        }
        finally
        {
            RefreshStatsBtn.IsEnabled = true;
        }
    }

    private void RenderServerDisks(List<ServerDiskStat> disks)
    {
        ServerDisksPanel.Children.Clear();
        if (disks.Count <= 1)
        {
            ServerDisksPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ServerDisksPanel.Visibility = Visibility.Visible;
        foreach (var d in disks)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
            var head = new Grid { Margin = new Thickness(0, 0, 0, 3) };
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = d.Mounts.Count > 0 ? $"{d.Label} • {string.Join(", ", d.Mounts)}" : d.Label,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 8, 0)
            };
            title.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Grid.SetColumn(title, 0);

            var cap = new TextBlock
            {
                Text = $"{FormatBytes(d.FreeBytes)} своб. из {FormatBytes(d.TotalBytes)}",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            };
            cap.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetColumn(cap, 1);

            head.Children.Add(title);
            head.Children.Add(cap);

            var bar = new System.Windows.Controls.ProgressBar
            {
                Height = 4,
                Minimum = 0,
                Maximum = 100,
                Value = d.TotalBytes > 0 ? Math.Clamp((double)d.UsedBytes / d.TotalBytes * 100.0, 0, 100) : 0,
                BorderThickness = new Thickness(0)
            };
            bar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "AccentBrush");
            bar.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "BgInputBrush");

            row.Children.Add(head);
            row.Children.Add(bar);
            ServerDisksPanel.Children.Add(row);
        }
    }

    private void RenderServerMounts(List<ServerMountPoint> mounts)
    {
        ServerMountsPanel.Children.Clear();
        var extras = mounts.Where(m => m.VirtualPath != "/").ToList();
        if (extras.Count == 0)
        {
            ServerMountsCard.Visibility = Visibility.Collapsed;
            return;
        }

        ServerMountsCard.Visibility = Visibility.Visible;
        var mountedMap = _mountService.MountedExtraDrives.ToDictionary(x => x.VirtualPath, x => x.Drive, StringComparer.OrdinalIgnoreCase);

        foreach (var mp in extras)
        {
            var binding = _settings.ExtraMounts.FirstOrDefault(e => string.Equals(e.VirtualPath, mp.VirtualPath, StringComparison.OrdinalIgnoreCase));
            if (binding is null)
            {
                binding = new ExtraMountBinding
                {
                    VirtualPath = mp.VirtualPath,
                    Label = mp.Name,
                    DriveLetter = SuggestFreeExtraDriveLetter(_settings.DriveLetter),
                    Enabled = false
                };
                _settings.ExtraMounts.Add(binding);
            }

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var toggle = new System.Windows.Controls.CheckBox
            {
                Style = (Style)FindResource("ThemedCheckBoxStyle"),
                IsChecked = binding.Enabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            var labelText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelText.Children.Add(new TextBlock
            {
                Text = mp.Name,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            var sub = new TextBlock
            {
                Text = mp.TotalBytes > 0 ? $"{mp.VirtualPath} • {FormatBytes(mp.FreeBytes)} своб. из {FormatBytes(mp.TotalBytes)}" : mp.VirtualPath,
                FontSize = 11.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            sub.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            labelText.Children.Add(sub);
            toggle.Content = labelText;
            Grid.SetColumn(toggle, 0);

            var driveBox = new System.Windows.Controls.ComboBox
            {
                Style = (Style)FindResource("ThemedComboBoxStyle"),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_mountService.IsMounted
            };
            var driveOpts = RcloneMountService.GetDriveOptions(mountedMap.TryGetValue(mp.VirtualPath, out var activeEx) ? activeEx : null);
            driveBox.ItemsSource = driveOpts;
            driveBox.SelectedItem = driveOpts.FirstOrDefault(o => string.Equals(o.Letter, binding.DriveLetter, StringComparison.OrdinalIgnoreCase))
                ?? driveOpts.FirstOrDefault(o => !o.IsBusy && !string.Equals(o.Letter, _settings.DriveLetter, StringComparison.OrdinalIgnoreCase))
                ?? driveOpts.First();
            Grid.SetColumn(driveBox, 2);

            toggle.Checked += (_, _) => { binding.Enabled = true; binding.Label = mp.Name; _store.SaveSettings(_settings); };
            toggle.Unchecked += (_, _) => { binding.Enabled = false; _store.SaveSettings(_settings); };
            driveBox.SelectionChanged += (_, _) =>
            {
                if (driveBox.SelectedItem is DriveOption opt)
                {
                    binding.DriveLetter = opt.Letter;
                    _store.SaveSettings(_settings);
                }
            };

            var openBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Height = 30,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
                Content = "Открыть",
                IsEnabled = mountedMap.ContainsKey(mp.VirtualPath)
            };
            openBtn.Click += (_, _) =>
            {
                if (mountedMap.TryGetValue(mp.VirtualPath, out var d))
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"{d}\\", UseShellExecute = true });
            };
            Grid.SetColumn(openBtn, 4);

            grid.Children.Add(toggle);
            grid.Children.Add(driveBox);
            grid.Children.Add(openBtn);
            ServerMountsPanel.Children.Add(grid);
        }
    }

    private string SuggestFreeExtraDriveLetter(string primary)
    {
        var used = _settings.ExtraMounts.Select(e => e.DriveLetter).Append(primary).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var free = RcloneMountService.GetDriveOptions()
            .FirstOrDefault(o => !o.IsBusy && !used.Contains(o.Letter));
        return free?.Letter ?? "Y:";
    }

    private void OnDriveLetterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing || DriveLetterCombo.SelectedItem is not DriveOption opt) return;
        _settings.DriveLetter = opt.Letter;
        _store.SaveSettings(_settings);
    }

    private void OnProtocolChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SftpHostPanel is null) return;
        ToggleProtocolInputs();
    }

    private void OnApplyImportLinkClick(object sender, RoutedEventArgs e)
    {
        var raw = ImportLinkBox.Text;
        if (string.IsNullOrWhiteSpace(raw) && System.Windows.Clipboard.ContainsText())
        {
            raw = System.Windows.Clipboard.GetText();
            ImportLinkBox.Text = raw;
        }
        ApplyParsedProfile(raw);
    }

    private void OnImportFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Открыть файл профиля AuraCloud",
            Filter = "Профиль AuraCloud (*.auracloud;*.json)|*.auracloud;*.json|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            var content = File.ReadAllText(dlg.FileName);
            ApplyParsedProfile(content);
        }
    }

    private void ApplyParsedProfile(string raw)
    {
        try
        {
            var parsed = SettingsAndSecrets.ParseConnectInput(raw);
            if (parsed is null)
            {
                SetConnectFeedback("Не удалось распознать ссылку auracloud:// или файл .auracloud.", isError: true);
                return;
            }

            if (!string.IsNullOrWhiteSpace(parsed.WebUrl)) PortalUrlBox.Text = parsed.WebUrl;
            if (!string.IsNullOrWhiteSpace(parsed.LanWebUrl)) _settings.LanWebUrl = parsed.LanWebUrl;
            if (!string.IsNullOrWhiteSpace(parsed.SftpHost)) SftpHostBox.Text = parsed.SftpHost;
            if (!string.IsNullOrWhiteSpace(parsed.LanHost)) LanHostBox.Text = parsed.LanHost;
            if (parsed.SftpPort is > 0) SftpPortBox.Text = parsed.SftpPort.Value.ToString();
            if (!string.IsNullOrWhiteSpace(parsed.WebDavUrl)) WebDavUrlBox.Text = parsed.WebDavUrl;
            if (!string.IsNullOrWhiteSpace(parsed.Username)) UsernameBox.Text = parsed.Username;
            PasswordBox.Password = string.Empty;

            SetConnectFeedback("Профиль импортирован. Введите пароль и нажмите «Войти и сохранить».", isError: false);
            PasswordBox.Focus();
        }
        catch (Exception ex)
        {
            SetConnectFeedback($"Ошибка разбора профиля: {ex.Message}", isError: true);
        }
    }

    private async void OnSaveConnectClick(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(SftpPortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            SetConnectFeedback("Некорректный порт SFTP (1–65535).", isError: true);
            return;
        }

        var username = UsernameBox.Text.Trim();
        var password = PasswordBox.Password;
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
        {
            SetConnectFeedback("Укажите логин и пароль для авторизации.", isError: true);
            return;
        }

        _settings.CloudApiUrl = PortalUrlBox.Text.Trim().TrimEnd('/');
        _settings.Protocol = ProtocolCombo.SelectedIndex == 1 ? MountProtocol.WebDav : MountProtocol.Sftp;
        _settings.SftpHost = SftpHostBox.Text.Trim();
        _settings.LanHost = LanHostBox.Text.Trim();
        _settings.SftpPort = port;
        _settings.WebDavUrl = WebDavUrlBox.Text.Trim().TrimEnd('/');
        _settings.Username = username;

        _store.SaveSettings(_settings);
        _store.SavePassword(password);
        UpdateEndpointSummary();

        SaveConnectBtn.IsEnabled = false;
        SetConnectFeedback("Проверка авторизации на сервере...", isError: false);

        try
        {
            var effectiveUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(_settings);
            if (string.IsNullOrWhiteSpace(effectiveUrl))
            {
                if (_settings.Protocol == MountProtocol.Sftp &&
                    (!string.IsNullOrWhiteSpace(_settings.SftpHost) || !string.IsNullOrWhiteSpace(_settings.LanHost)))
                {
                    var probeHost = !string.IsNullOrWhiteSpace(_settings.LanHost) && _settings.PreferLan
                        ? _settings.LanHost
                        : _settings.SftpHost;
                    var reachable = await RcloneMountService.IsTcpReachableAsync(probeHost, _settings.SftpPort, 1500)
                        || await RcloneMountService.IsTcpReachableAsync(_settings.SftpHost, _settings.SftpPort, 1500);
                    if (!reachable)
                    {
                        _settings.IsAuthenticated = false;
                        _store.SaveSettings(_settings);
                        _onAuthChanged(false);
                        SetConnectFeedback("Не удалось подключиться к SFTP-серверу.", isError: true);
                        return;
                    }

                    _settings.IsAuthenticated = true;
                    _store.SaveSettings(_settings);
                    _onAuthChanged(true);
                    SetConnectFeedback("Параметры сохранены локально.", isError: false);
                    NavDriveBtn.IsChecked = true;
                    return;
                }

                _settings.IsAuthenticated = false;
                _store.SaveSettings(_settings);
                _onAuthChanged(false);
                SetConnectFeedback("Укажите адрес веб-портала или хост сервера.", isError: true);
                return;
            }

            var res = await _apiClient.CheckUserAsync(effectiveUrl, _settings.Username, password);
            if (res.Success)
            {
                _settings.IsAuthenticated = true;
                if (!string.IsNullOrWhiteSpace(res.CanonicalUsername) &&
                    !string.Equals(_settings.Username, res.CanonicalUsername, StringComparison.Ordinal))
                {
                    _settings.Username = res.CanonicalUsername;
                    UsernameBox.Text = res.CanonicalUsername;
                }
                if (!string.IsNullOrWhiteSpace(res.LanHost))
                {
                    _settings.LanHost = res.LanHost;
                    LanHostBox.Text = res.LanHost;
                }
                if (!string.IsNullOrWhiteSpace(res.LanWebUrl))
                    _settings.LanWebUrl = res.LanWebUrl;

                _store.SaveSettings(_settings);
                _onAuthChanged(true);
                SetConnectFeedback("Авторизация подтверждена и сохранена в DPAPI.", isError: false);
                ApplyApiStats(res);
                NavDriveBtn.IsChecked = true;
            }
            else
            {
                _settings.IsAuthenticated = false;
                _store.SaveSettings(_settings);
                if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                {
                    _store.SavePassword(string.Empty);
                    PasswordBox.Password = string.Empty;
                }
                _onAuthChanged(false);
                SetConnectFeedback($"Ошибка авторизации: {res.ErrorMessage}", isError: true);
            }
        }
        finally
        {
            SaveConnectBtn.IsEnabled = true;
        }
    }

    private async void OnLogoutClick(object sender, RoutedEventArgs e)
    {
        if (_mountService.IsMounted)
            await _mountService.UnmountAsync();

        _settings.IsAuthenticated = false;
        _store.SaveSettings(_settings);
        _store.SavePassword(string.Empty);
        PasswordBox.Password = string.Empty;
        StorageUsedText.Text = "Нет данных — нажмите «Обновить»";
        StorageSourceText.Text = string.Empty;
        StorageProgressBar.Value = 0;

        _onAuthChanged(false);
        SetConnectFeedback("Вы вышли из учётной записи.", isError: false);
    }

    private void ApplyApiStats(ApiUserCheckResult res)
    {
        long total = 0;
        long used = 0;
        long free = 0;
        string source = "";

        if (res.QuotaSize is > 0 && res.UsedBytes is >= 0)
        {
            total = res.QuotaSize.Value;
            used = res.UsedBytes.Value;
            free = Math.Max(0, total - used);
            source = "Квота пользователя (AuraCloud)";
        }
        else if (res.DiskTotalBytes is > 0 && res.DiskFreeBytes is >= 0)
        {
            total = res.DiskTotalBytes.Value;
            free = res.DiskFreeBytes.Value;
            used = Math.Max(0, total - free);
            source = "Диск сервера (AuraCloud)";
        }

        if (total <= 0) return;
        StorageProgressBar.Value = Math.Clamp((double)used / total * 100.0, 0, 100);
        StorageUsedText.Text = $"Занято {FormatBytes(used)} из {FormatBytes(total)} • свободно {FormatBytes(free)}";
        StorageSourceText.Text = source;
    }

    private void SetConnectFeedback(string text, bool isError)
    {
        ConnectFeedbackText.Text = text;
        ConnectFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, isError ? "DangerBrush" : "SuccessBrush");
    }

    private void OnThemeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings.Theme = ThemeCombo.SelectedIndex switch
        {
            1 => ThemePreference.Light,
            2 => ThemePreference.System,
            _ => ThemePreference.Dark
        };
        _store.SaveSettings(_settings);
        ThemeService.Apply(_settings.Theme, this);
    }

    private void OnBehaviorSettingChanged(object sender, RoutedEventArgs e)
    {
        if (_initializing) return;
        _settings.AutoConnectOnStart = AutoConnectToggle.IsChecked == true;
        _settings.PreferLan = PreferLanToggle.IsChecked == true;
        _settings.ExplorerContextMenuEnabled = ContextMenuToggle.IsChecked == true;
        _settings.GlobalHotkeyEnabled = GlobalHotkeyToggle.IsChecked == true;
        _store.SaveSettings(_settings);
        SettingsAndSecrets.SetStartupEnabled(StartupToggle.IsChecked == true);
        try { SettingsAndSecrets.SetExplorerContextMenuEnabled(_settings.ExplorerContextMenuEnabled); } catch { }
        _applyHotkeySettings(_settings);
        UpdateEndpointSummary();
    }

    private void OnVfsModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings.VfsCacheMode = VfsModeCombo.SelectedIndex == 1 ? "writes" : "full";
        var cacheVis = _settings.VfsCacheMode == "writes" ? Visibility.Collapsed : Visibility.Visible;
        VfsCacheSizePanel.Visibility = cacheVis;
        VfsCacheDirPanel.Visibility = cacheVis;
        _store.SaveSettings(_settings);
    }

    private void SelectVfsCacheSize(int gb)
    {
        for (int i = 0; i < VfsCacheSizeCombo.Items.Count; i++)
        {
            if (VfsCacheSizeCombo.Items[i] is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), out var val) && val == gb)
            {
                VfsCacheSizeCombo.SelectedIndex = i;
                return;
            }
        }
        VfsCacheSizeCombo.SelectedIndex = 1; // 25 ГБ
    }

    private void OnVfsCacheSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        if (VfsCacheSizeCombo.SelectedItem is ComboBoxItem item &&
            int.TryParse(item.Tag?.ToString(), out var gb))
        {
            _settings.VfsCacheMaxSizeGb = gb;
            _store.SaveSettings(_settings);
            UpdateVfsCacheDirLabel();
        }
    }

    private void RefreshVfsCacheUsage()
    {
        if (VfsCacheUsageText is null) return;
        var bytes = RcloneMountService.GetVfsCacheUsedBytes(_settings);
        VfsCacheUsageText.Text = $"Занято: {FormatBytes(bytes)}";
        UpdateVfsCacheDirLabel();
    }

    private void UpdateVfsCacheDirLabel()
    {
        if (VfsCacheDirText is null) return;
        var dir = RcloneMountService.GetVfsCacheDirectory(_settings);
        string freeHint = "";
        try
        {
            var root = Path.GetPathRoot(dir);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                if (di.IsReady)
                {
                    var freeGb = di.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    freeHint = freeGb < _settings.VfsCacheMaxSizeGb
                        ? $" (своб. {FormatBytes(di.AvailableFreeSpace)} — меньше лимита!)"
                        : $" (своб. {FormatBytes(di.AvailableFreeSpace)})";
                }
            }
        }
        catch { }

        var isDefault = string.IsNullOrWhiteSpace(_settings.VfsCacheDir);
        VfsCacheDirText.Text = (isDefault ? $"По умолчанию ({dir})" : dir) + freeHint;
        VfsCacheDirText.ToolTip = dir;
        if (ResetVfsCacheDirBtn is not null)
            ResetVfsCacheDirBtn.IsEnabled = !isDefault;
    }

    private void OnPickVfsCacheDirClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Папка для VFS-кэша (лучше на быстром диске со свободным местом)",
            InitialDirectory = Directory.Exists(RcloneMountService.GetVfsCacheDirectory(_settings))
                ? RcloneMountService.GetVfsCacheDirectory(_settings)
                : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.VfsCacheDir = dlg.FolderName;
            _store.SaveSettings(_settings);
            RefreshVfsCacheUsage();
        }
    }

    private void OnResetVfsCacheDirClick(object sender, RoutedEventArgs e)
    {
        _settings.VfsCacheDir = string.Empty;
        _store.SaveSettings(_settings);
        RefreshVfsCacheUsage();
    }

    private async void OnClearVfsCacheClick(object sender, RoutedEventArgs e)
    {
        ClearVfsCacheBtn.IsEnabled = false;
        try
        {
            await _mountService.ClearVfsCacheAsync(_settings);
            RefreshVfsCacheUsage();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, ex.Message, "AuraCloud", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        finally
        {
            ClearVfsCacheBtn.IsEnabled = true;
        }
    }

    private void UpdateDownloadTargetFolderLabel()
    {
        if (DownloadTargetFolderText is null) return;
        var dir = DownloadManagerService.ResolveDefaultDownloadFolder(_settings);
        DownloadTargetFolderText.Text = $"Папка: {dir}";
        DownloadTargetFolderText.ToolTip = dir;
    }

    private void ShowDownloadNotice(string? text)
    {
        if (DownloadNoticeBanner is null || DownloadNoticeText is null) return;
        if (string.IsNullOrWhiteSpace(text))
        {
            DownloadNoticeBanner.Visibility = Visibility.Collapsed;
            return;
        }
        DownloadNoticeText.Text = text;
        DownloadNoticeBanner.Visibility = Visibility.Visible;
    }

    private void OnPickDownloadFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Папка для скачивания",
            InitialDirectory = DownloadManagerService.ResolveDefaultDownloadFolder(_settings)
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _settings.DefaultDownloadDir = dlg.FolderName;
            _store.SaveSettings(_settings);
            UpdateDownloadTargetFolderLabel();
        }
    }

    private void OnPickDriveFilesClick(object sender, RoutedEventArgs e)
    {
        var drive = !string.IsNullOrWhiteSpace(_mountService.MountedDrive)
            ? _mountService.MountedDrive
            : SettingsAndSecrets.NormalizeDriveLetter(_settings.DriveLetter);
        var root = $"{drive}\\";
        if (!Directory.Exists(root))
        {
            ShowDownloadNotice("Сначала подключите диск во вкладке «Диск».");
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Выберите файлы на диске AuraCloud",
            InitialDirectory = root,
            Multiselect = true,
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true && dlg.FileNames.Length > 0)
        {
            EnqueueLocalMountPaths(dlg.FileNames);
        }
    }

    private void OnDownloadDragOver(object sender, System.Windows.DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)
            ? System.Windows.DragDropEffects.Copy
            : System.Windows.DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDownloadDrop(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            EnqueueLocalMountPaths(files);
        }
    }

    private void EnqueueLocalMountPaths(IEnumerable<string> localPaths)
    {
        ShowDownloadNotice(null);
        var targetFolder = DownloadManagerService.ResolveDefaultDownloadFolder(_settings);
        Directory.CreateDirectory(targetFolder);

        var added = 0;
        var skipped = 0;
        foreach (var rawPath in localPaths)
        {
            if (!DownloadManagerService.TryMapMountedPathToRemote(rawPath, _settings, _mountService.MountedDrive, out var remotePath, _mountService.MountedExtraDrives))
            {
                skipped++;
                continue;
            }

            var isDir = Directory.Exists(rawPath);
            long sizeHint = 0;
            if (!isDir && File.Exists(rawPath))
            {
                try { sizeHint = new FileInfo(rawPath).Length; } catch { }
            }

            var itemName = remotePath == "/"
                ? "AuraCloud"
                : remotePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
            var targetPath = isDir
                ? Path.Combine(targetFolder, itemName)
                : ResolveUniqueTargetFilePath(targetFolder, itemName);

            _downloadManager.EnqueueDownload(remotePath, isDir, targetPath, sizeHint);
            added++;
        }

        if (added == 0 && skipped > 0)
        {
            ShowDownloadNotice("Выберите файл или папку с подключённого диска AuraCloud.");
        }
        else if (skipped > 0)
        {
            ShowDownloadNotice($"Добавлено: {added}. Пропущено вне диска AuraCloud: {skipped}.");
        }
    }

    private static string ResolveUniqueTargetFilePath(string folder, string fileName)
    {
        var candidate = Path.Combine(folder, fileName);
        if (!File.Exists(candidate) || File.Exists(candidate + ".auracloud-state"))
            return candidate;

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int i = 1; i < 1000; i++)
        {
            var next = Path.Combine(folder, $"{stem} ({i}){ext}");
            if (!File.Exists(next) || File.Exists(next + ".auracloud-state"))
                return next;
        }
        return candidate;
    }

    private void OnResumeAllDownloadsClick(object sender, RoutedEventArgs e)
    {
        _downloadManager.ResumeAllPaused();
    }

    private void OnClearFinishedDownloadsClick(object sender, RoutedEventArgs e)
    {
        _downloadManager.ClearFinished();
    }

    private void RefreshDownloadsUi()
    {
        if (DownloadsListPanel is null || DownloadsEmptyState is null) return;

        var tasks = _downloadManager.GetTasksSnapshot();
        var hasPausedOrFailed = tasks.Any(t => t.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Failed);
        ResumeAllBtn.Visibility = hasPausedOrFailed ? Visibility.Visible : Visibility.Collapsed;
        ClearFinishedDownloadsBtn.IsEnabled = tasks.Any(t => t.Status is DownloadTaskStatus.Completed or DownloadTaskStatus.Canceled);
        DownloadsEmptyState.Visibility = tasks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var activeIds = tasks.Select(t => t.Id).ToHashSet();
        var staleIds = _downloadRows.Keys.Where(id => !activeIds.Contains(id)).ToList();
        foreach (var id in staleIds)
        {
            DownloadsListPanel.Children.Remove(_downloadRows[id].Root);
            _downloadRows.Remove(id);
        }

        for (int i = 0; i < tasks.Count; i++)
        {
            var task = tasks[i];
            if (!_downloadRows.TryGetValue(task.Id, out var row))
            {
                row = CreateDownloadRow(task);
                _downloadRows[task.Id] = row;
                DownloadsListPanel.Children.Insert(Math.Min(i, DownloadsListPanel.Children.Count), row.Root);
            }
            else if (DownloadsListPanel.Children.IndexOf(row.Root) != i)
            {
                DownloadsListPanel.Children.Remove(row.Root);
                DownloadsListPanel.Children.Insert(Math.Min(i, DownloadsListPanel.Children.Count), row.Root);
            }

            UpdateDownloadRow(row, task);
        }
    }

    private DownloadRowRefs CreateDownloadRow(DownloadTaskRecord task)
    {
        var card = new Border
        {
            Style = (Style)FindResource("SectionCardStyle"),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 0, 0, 10)
        };

        var stack = new StackPanel();

        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var titlePanel = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        var itemIcon = new System.Windows.Shapes.Path
        {
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            Data = Geometry.Parse(task.IsDirectory
                ? "M3,6 A2,2 0 0 1 5,4 H9 L11,7 H19 A2,2 0 0 1 21,9 V18 A2,2 0 0 1 19,20 H5 A2,2 0 0 1 3,18 Z"
                : "M6,2 H14 L19,7 V20 A2,2 0 0 1 17,22 H6 A2,2 0 0 1 4,20 V4 A2,2 0 0 1 6,2 Z M14,2 V7 H19")
        };
        itemIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, task.IsDirectory ? "AccentBrush" : "TextSecondaryBrush");

        var titleText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        titlePanel.Children.Add(itemIcon);
        titlePanel.Children.Add(titleText);
        Grid.SetColumn(titlePanel, 0);

        var statusBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center
        };
        var statusText = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        statusBadge.Child = statusText;
        Grid.SetColumn(statusBadge, 1);

        topGrid.Children.Add(titlePanel);
        topGrid.Children.Add(statusBadge);

        var progressBar = new System.Windows.Controls.ProgressBar
        {
            Height = 6,
            Minimum = 0,
            Maximum = 100,
            BorderThickness = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 8)
        };
        progressBar.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "AccentBrush");
        progressBar.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "BgInputBrush");

        var bottomGrid = new Grid();
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottomGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var metaText = new TextBlock
        {
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        };
        metaText.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(metaText, 0);

        var actionsPanel = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var pauseResumeBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Margin = new Thickness(0, 0, 6, 0)
        };
        pauseResumeBtn.Click += (_, _) =>
        {
            var current = _downloadManager.GetTasksSnapshot().FirstOrDefault(x => x.Id == task.Id);
            if (current is null) return;
            if (current.Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Queued)
                _downloadManager.PauseTask(task.Id);
            else if (current.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Failed)
                _downloadManager.ResumeTask(task.Id);
        };

        var openFolderBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Content = "Папка",
            Margin = new Thickness(0, 0, 6, 0)
        };
        openFolderBtn.Click += (_, _) =>
        {
            var current = _downloadManager.GetTasksSnapshot().FirstOrDefault(x => x.Id == task.Id);
            if (current is null) return;
            var dir = current.IsDirectory
                ? (Directory.Exists(current.LocalTargetPath) ? current.LocalTargetPath : Path.GetDirectoryName(current.LocalTargetPath))
                : Path.GetDirectoryName(current.LocalTargetPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{dir}\"", UseShellExecute = true });
            }
        };

        var removeBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("DangerButtonStyle"),
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            FontSize = 12,
            Content = "✕",
            ToolTip = "Отменить и убрать"
        };
        removeBtn.Click += (_, _) => _downloadManager.CancelAndRemoveTask(task.Id);

        actionsPanel.Children.Add(pauseResumeBtn);
        actionsPanel.Children.Add(openFolderBtn);
        actionsPanel.Children.Add(removeBtn);
        Grid.SetColumn(actionsPanel, 1);

        bottomGrid.Children.Add(metaText);
        bottomGrid.Children.Add(actionsPanel);

        stack.Children.Add(topGrid);
        stack.Children.Add(progressBar);
        stack.Children.Add(bottomGrid);
        card.Child = stack;

        return new DownloadRowRefs(card, titleText, statusBadge, statusText, progressBar, metaText, pauseResumeBtn);
    }

    private static void UpdateDownloadRow(DownloadRowRefs row, DownloadTaskRecord task)
    {
        row.TitleText.Text = task.DisplayName;
        row.TitleText.ToolTip = $"{task.RemotePath} → {task.LocalTargetPath}";

        var pct = task.TotalBytes > 0
            ? Math.Clamp(task.BytesTransferred * 100.0 / task.TotalBytes, 0, 100)
            : (task.Status == DownloadTaskStatus.Completed ? 100 : 0);
        row.ProgressBar.Value = pct;
        row.ProgressBar.IsIndeterminate = task.Status == DownloadTaskStatus.Downloading && task.TotalBytes <= 0;

        var (badgeText, fgKey, bgKey) = task.Status switch
        {
            DownloadTaskStatus.Downloading => ("Загрузка", "AccentBrush", "AccentSubtleBrush"),
            DownloadTaskStatus.Queued => ("В очереди", "TextSecondaryBrush", "BgInputBrush"),
            DownloadTaskStatus.Paused => ("Пауза", "WarningBrush", "BgInputBrush"),
            DownloadTaskStatus.Completed => ("Готово", "SuccessBrush", "BgInputBrush"),
            DownloadTaskStatus.Failed => ("Ошибка", "DangerBrush", "DangerBgBrush"),
            _ => ("Отменено", "TextMutedBrush", "BgInputBrush")
        };
        row.StatusText.Text = badgeText;
        row.StatusText.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
        row.StatusBadge.SetResourceReference(Border.BackgroundProperty, bgKey);

        var parts = new List<string>();
        if (task.TotalBytes > 0)
            parts.Add($"{FormatBytes(task.BytesTransferred)} / {FormatBytes(task.TotalBytes)} ({pct:0.#}%)");
        else if (task.BytesTransferred > 0)
            parts.Add(FormatBytes(task.BytesTransferred));

        if (task.Status == DownloadTaskStatus.Downloading && task.SpeedBytesPerSec > 1024)
            parts.Add($"{FormatBytes((long)task.SpeedBytesPerSec)}/с");

        if (!string.IsNullOrWhiteSpace(task.ErrorMessage) && task.Status == DownloadTaskStatus.Failed)
            parts.Add(task.ErrorMessage);
        else if (!string.IsNullOrWhiteSpace(task.StatusNote) && task.Status != DownloadTaskStatus.Completed)
            parts.Add(task.StatusNote);
        else
            parts.Add(task.LocalTargetPath);

        row.MetaText.Text = string.Join(" • ", parts);
        row.MetaText.ToolTip = row.MetaText.Text;

        if (task.Status is DownloadTaskStatus.Downloading or DownloadTaskStatus.Queued)
        {
            row.PauseResumeBtn.Visibility = Visibility.Visible;
            row.PauseResumeBtn.Content = "Пауза";
        }
        else if (task.Status is DownloadTaskStatus.Paused or DownloadTaskStatus.Failed)
        {
            row.PauseResumeBtn.Visibility = Visibility.Visible;
            row.PauseResumeBtn.Content = "Продолжить";
        }
        else
        {
            row.PauseResumeBtn.Visibility = Visibility.Collapsed;
        }
    }

    private sealed record DownloadRowRefs(
        Border Root,
        TextBlock TitleText,
        Border StatusBadge,
        TextBlock StatusText,
        System.Windows.Controls.ProgressBar ProgressBar,
        TextBlock MetaText,
        System.Windows.Controls.Button PauseResumeBtn);

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        CheckUpdatesBtn.IsEnabled = false;
        UpdateStatusBox.Visibility = Visibility.Visible;
        UpdateStatusTitle.Text = "Проверка подписи и манифеста обновлений...";
        UpdateNotesText.Text = "";
        InstallUpdateBtn.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _updateService.CheckAsync(_settings.GithubRepo, _settings.UpdateChannel);
            _pendingUpdate = res;

            if (!string.IsNullOrEmpty(res.Error))
            {
                UpdateStatusTitle.Text = res.Error;
                UpdateStatusTitle.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
                return;
            }

            if (!res.UpdateAvailable)
            {
                UpdateStatusTitle.Text = $"Установлена актуальная версия v{res.CurrentVersion} (Ed25519 подтверждена)";
                UpdateStatusTitle.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
                return;
            }

            UpdateStatusTitle.Text = $"Доступна версия v{res.LatestVersion} ({FormatBytes(res.Size ?? 0)}, подпись Ed25519 подтверждена)";
            UpdateStatusTitle.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            UpdateNotesText.Text = res.Notes ?? "";
            InstallUpdateBtn.Visibility = Visibility.Visible;
        }
        finally
        {
            CheckUpdatesBtn.IsEnabled = true;
        }
    }

    private async void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate is null || !_pendingUpdate.UpdateAvailable) return;
        InstallUpdateBtn.IsEnabled = false;
        InstallUpdateBtn.Content = "Загрузка и проверка SHA-256...";
        try
        {
            await _updateService.DownloadAndInstallAsync(_pendingUpdate, _mountService);
            _exitAction();
        }
        catch (Exception ex)
        {
            UpdateStatusTitle.Text = $"Ошибка обновления: {ex.Message}";
            UpdateStatusTitle.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            InstallUpdateBtn.IsEnabled = true;
            InstallUpdateBtn.Content = "Установить обновление";
        }
    }

    #region Offline Mirrors

    private void OnOfflinePickRemoteClick(object sender, RoutedEventArgs e)
    {
        var mounted = _mountService.MountedDrive;
        if (string.IsNullOrEmpty(mounted) || !Directory.Exists($"{mounted}\\"))
        {
            ShowOfflineNotice("Диск не подключён — введите путь на сервере вручную (например, /Obsidian).");
            return;
        }

        var dialog = new OpenFolderDialog
        {
            Title = "Выберите папку на подключённом диске AuraCloud",
            InitialDirectory = $"{mounted}\\"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        var selected = dialog.FolderName;
        var root = $"{mounted}\\";
        if (!selected.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            ShowOfflineNotice($"Выберите папку внутри диска {mounted}\\.");
            return;
        }

        var rel = selected[root.Length..].Replace('\\', '/').Trim('/');
        OfflineRemotePathBox.Text = string.IsNullOrEmpty(rel) ? "/" : $"/{rel}";
        if (string.IsNullOrWhiteSpace(OfflineNameBox.Text) && !string.IsNullOrEmpty(rel))
            OfflineNameBox.Text = Path.GetFileName(selected);
        OfflineNoticeBanner.Visibility = Visibility.Collapsed;
    }

    private void OnOfflinePickLocalClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Выберите локальную папку для офлайн-копии"
        };
        if (Directory.Exists(OfflineLocalPathBox.Text))
            dialog.InitialDirectory = OfflineLocalPathBox.Text;

        if (dialog.ShowDialog(this) != true)
            return;

        OfflineLocalPathBox.Text = dialog.FolderName;
        if (string.IsNullOrWhiteSpace(OfflineNameBox.Text))
            OfflineNameBox.Text = Path.GetFileName(dialog.FolderName.TrimEnd('\\', '/'));
    }

    private void OnOfflineAddClick(object sender, RoutedEventArgs e)
    {
        var remotePath = OfflineRemotePathBox.Text.Trim().Replace('\\', '/');
        if (string.IsNullOrEmpty(remotePath))
            remotePath = "/";
        if (!remotePath.StartsWith('/'))
            remotePath = "/" + remotePath;

        var localPath = OfflineLocalPathBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(localPath))
        {
            ShowOfflineNotice("Укажите локальную папку на ПК.");
            return;
        }

        var name = OfflineNameBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
            name = Path.GetFileName(localPath.TrimEnd('\\', '/')) ?? "Офлайн-папка";

        try
        {
            Directory.CreateDirectory(localPath);
        }
        catch (Exception ex)
        {
            ShowOfflineNotice($"Не удалось создать локальную папку: {ex.Message}");
            return;
        }

        var settings = _store.LoadSettings();
        var pair = new OfflineMirrorPair
        {
            Name = name,
            RemotePath = remotePath,
            LocalPath = localPath,
            Enabled = true,
            RealtimeEnabled = OfflineRealtimeCheck.IsChecked == true,
            Initialized = false
        };
        settings.OfflineMirrors.Add(pair);
        _store.SaveSettings(settings);
        _settings = settings;

        OfflineNameBox.Text = string.Empty;
        OfflineRemotePathBox.Text = "/";
        OfflineLocalPathBox.Text = string.Empty;
        OfflineNoticeBanner.Visibility = Visibility.Collapsed;

        _offlineMirrorService.ReloadWatchers();
        RefreshOfflineUi();
        _ = _offlineMirrorService.SyncNowAsync(pair.Id);
    }

    private void OnOfflineSyncAllClick(object sender, RoutedEventArgs e)
    {
        _offlineMirrorService.TriggerPullAll();
        RefreshOfflineUi();
    }

    private void ShowOfflineNotice(string text)
    {
        OfflineNoticeText.Text = text;
        OfflineNoticeBanner.Visibility = Visibility.Visible;
    }

    private void RefreshOfflineUi()
    {
        if (OfflineListPanel is null) return;
        var pairs = _store.LoadSettings().OfflineMirrors;
        OfflineListPanel.Children.Clear();
        OfflineEmptyState.Visibility = pairs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var pair in pairs)
        {
            var status = _offlineMirrorService.GetStatus(pair.Id);
            var card = new Border
            {
                Margin = new Thickness(0, 0, 0, 10)
            };
            card.SetResourceReference(StyleProperty, "SectionCardStyle");

            var root = new StackPanel();

            var header = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = pair.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(title, 0);
            header.Children.Add(title);

            var statusText = FormatOfflineStatus(status, pair);
            var statusBlock = new TextBlock
            {
                Text = statusText,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            };
            statusBlock.SetResourceReference(
                TextBlock.ForegroundProperty,
                status.State == OfflineMirrorState.Error
                    ? "DangerBrush"
                    : status.State == OfflineMirrorState.Syncing
                        ? "AccentBrush"
                        : "TextSecondaryBrush");
            Grid.SetColumn(statusBlock, 1);
            header.Children.Add(statusBlock);
            root.Children.Add(header);

            var pathsBlock = new TextBlock
            {
                Text = $"Сервер: {pair.RemotePath}  ↔  ПК: {pair.LocalPath}",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            };
            pathsBlock.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
            root.Children.Add(pathsBlock);

            var actions = new Grid();
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var realtimeToggle = new System.Windows.Controls.CheckBox
            {
                Content = "Автосинхронизация",
                IsChecked = pair.RealtimeEnabled,
                VerticalAlignment = VerticalAlignment.Center
            };
            realtimeToggle.SetResourceReference(ForegroundProperty, "TextPrimaryBrush");
            var pairId = pair.Id;
            realtimeToggle.Click += (_, _) =>
            {
                var st = _store.LoadSettings();
                var target = st.OfflineMirrors.FirstOrDefault(p => p.Id == pairId);
                if (target is null) return;
                target.RealtimeEnabled = realtimeToggle.IsChecked == true;
                _store.SaveSettings(st);
                _settings = st;
                _offlineMirrorService.ReloadWatchers();
            };
            Grid.SetColumn(realtimeToggle, 0);
            actions.Children.Add(realtimeToggle);

            var btnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };

            var syncBtn = new System.Windows.Controls.Button
            {
                Content = "Синхр. сейчас",
                Margin = new Thickness(0, 0, 8, 0)
            };
            syncBtn.SetResourceReference(StyleProperty, "SecondaryButtonStyle");
            syncBtn.Click += (_, _) => _ = _offlineMirrorService.SyncNowAsync(pairId);
            btnRow.Children.Add(syncBtn);

            var openBtn = new System.Windows.Controls.Button
            {
                Content = "Открыть",
                Margin = new Thickness(0, 0, 8, 0)
            };
            openBtn.SetResourceReference(StyleProperty, "SecondaryButtonStyle");
            var localPathCopy = pair.LocalPath;
            openBtn.Click += (_, _) =>
            {
                try
                {
                    Directory.CreateDirectory(localPathCopy);
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{localPathCopy}\"") { UseShellExecute = true });
                }
                catch (Exception ex)
                {
                    ShowOfflineNotice($"Не удалось открыть папку: {ex.Message}");
                }
            };
            btnRow.Children.Add(openBtn);

            var deleteBtn = new System.Windows.Controls.Button
            {
                Content = "Удалить"
            };
            deleteBtn.SetResourceReference(StyleProperty, "SecondaryButtonStyle");
            deleteBtn.Click += (_, _) =>
            {
                var st = _store.LoadSettings();
                st.OfflineMirrors.RemoveAll(p => p.Id == pairId);
                _store.SaveSettings(st);
                _settings = st;
                _offlineMirrorService.RemovePairState(pairId);
                RefreshOfflineUi();
            };
            btnRow.Children.Add(deleteBtn);

            Grid.SetColumn(btnRow, 1);
            actions.Children.Add(btnRow);
            root.Children.Add(actions);

            card.Child = root;
            OfflineListPanel.Children.Add(card);
        }
    }

    private static string FormatOfflineStatus(OfflineMirrorStatus status, OfflineMirrorPair pair)
    {
        var lastUtc = status.LastSyncUtc ?? pair.LastSyncUtc;
        var timePart = lastUtc.HasValue
            ? $"Обновлено: {lastUtc.Value.ToLocalTime():dd.MM HH:mm}"
            : "Ещё не синхронизировано";

        return status.State switch
        {
            OfflineMirrorState.Syncing => "Синхронизация…",
            OfflineMirrorState.Pending => $"Ожидает отправки · {timePart}",
            OfflineMirrorState.Offline => $"Нет сети (в очереди) · {timePart}",
            OfflineMirrorState.Error => string.IsNullOrWhiteSpace(status.Message)
                ? $"Ошибка · {timePart}"
                : $"Ошибка: {status.Message}",
            _ => pair.PendingLocalChanges ? $"Ожидает отправки · {timePart}" : timePart
        };
    }

    #endregion

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 Б";
        string[] units = ["Б", "КБ", "МБ", "ГБ", "ТБ"];
        double value = bytes;
        var idx = 0;
        while (value >= 1024 && idx < units.Length - 1)
        {
            value /= 1024;
            idx++;
        }
        return $"{(value >= 10 || idx == 0 ? value.ToString("0") : value.ToString("0.0"))} {units[idx]}";
    }
}
