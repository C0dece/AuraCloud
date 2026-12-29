using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AuraCloud.Models;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using ComboBox = System.Windows.Controls.ComboBox;
using DataFormats = System.Windows.DataFormats;
using DragDropEffects = System.Windows.DragDropEffects;
using DragEventArgs = System.Windows.DragEventArgs;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MessageBox = System.Windows.MessageBox;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using TextBox = System.Windows.Controls.TextBox;

namespace AuraCloud.ServerManager;

public partial class MainWindow : Window
{
    private readonly ServerMonitorService _monitor;
    private readonly ServerVaultClient _vaultClient;
    private readonly Action<bool, string> _trayUpdater;
    private readonly DispatcherTimer _timer;
    private UiPrefs _prefs;
    private bool _init = true;
    private string _lastVersion = "1.0.0";

    // Explorer state
    private string _currentRelPath = "/";
    private readonly List<string> _navHistory = new() { "/" };
    private int _navHistoryIdx;
    private List<StorageEntryItem> _allFiles = new();
    private List<FileRowVm> _visibleFileRows = new();
    private readonly HashSet<string> _selectedPaths = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastAnchorPath;
    private bool _isGridView;
    private string _sortField = "name";
    private bool _sortAsc = true;
    private (bool IsCut, List<StorageEntryItem> Items)? _fileClipboard;
    private StorageEntryItem? _renamingItem;
    private System.Windows.Point? _fileDragStartPoint;
    private StorageEntryItem? _fileDragSource;

    // Users & Connect state
    private List<ServerUserItem> _lastUsers = new();
    private readonly ObservableCollection<UserFolderRowVm> _userFolderRows = new();
    private string _connectUrl = "";
    private string _connectJson = "";
    private string _connectSftp = "";
    private string _connectDav = "";
    private string _connectLan = "";

    private sealed record DriveChipItem(string Root, string ChipLabel);

    private sealed class BreadcrumbItem
    {
        public string Name { get; init; } = "";
        public string VirtualPath { get; init; } = "/";
        public bool ShowSeparator { get; init; }
        public FontWeight LabelWeight { get; init; }
        public Brush LabelBrush { get; init; } = Brushes.White;
    }

    private sealed class FileRowVm
    {
        public required StorageEntryItem Entry { get; init; }
        public string Name => Entry.Name;
        public bool IsDir => Entry.IsDir;
        public string IconGlyph => Entry.IconGlyph;
        public string SizeLabel => Entry.IsDir ? "Папка" : Entry.SizeLabel;
        public string ModifiedLabel => Entry.ModifiedLabel;
        public bool IsSelected { get; init; }
        public double RowOpacity { get; init; } = 1.0;
        public Brush RowBackground { get; init; } = Brushes.Transparent;
        public Brush TileBackground { get; init; } = Brushes.Transparent;
        public Brush TileBorderBrush { get; init; } = Brushes.Transparent;
        public Brush IconBrush { get; init; } = Brushes.Gray;
    }

    private sealed class UserFolderRowVm : INotifyPropertyChanged
    {
        private string _draftHomeDir = "";
        public string Username { get; init; } = "";
        public bool IsPortalAdmin { get; init; }
        public string PermissionsLabel { get; init; } = "";
        public string Description { get; init; } = "";
        public string OriginalHomeDir { get; set; } = "";
        public List<VirtualFolderEntry> VirtualFolders { get; set; } = new();

        public string VirtualFoldersSummary => VirtualFolders.Count == 0
            ? string.Empty
            : $"Разделы ({VirtualFolders.Count}): {string.Join(" · ", VirtualFolders.Select(v => $"{v.VirtualPath} → {v.MappedPath}"))}";

        public Visibility HasVirtualFoldersVisibility =>
            VirtualFolders.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        public string VfsButtonLabel =>
            VirtualFolders.Count > 0 ? $"+ Раздел ({VirtualFolders.Count})" : "+ Раздел";

        public string DraftHomeDir
        {
            get => _draftHomeDir;
            set
            {
                if (_draftHomeDir == value) return;
                _draftHomeDir = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(IsDirty));
                OnPropertyChanged(nameof(RowBackground));
            }
        }

        public bool VfsDirty { get; set; }

        public bool IsDirty =>
            VfsDirty || !string.Equals(DraftHomeDir.Trim(), OriginalHomeDir.Trim(), StringComparison.OrdinalIgnoreCase);

        public Brush RowBackground =>
            IsDirty
                ? (Application.Current.TryFindResource("AccentSubtleBrush") as Brush ?? Brushes.Transparent)
                : Brushes.Transparent;

        public void RefreshVfsBindings()
        {
            OnPropertyChanged(nameof(VirtualFolders));
            OnPropertyChanged(nameof(VirtualFoldersSummary));
            OnPropertyChanged(nameof(HasVirtualFoldersVisibility));
            OnPropertyChanged(nameof(VfsButtonLabel));
            OnPropertyChanged(nameof(IsDirty));
            OnPropertyChanged(nameof(RowBackground));
        }

        public void RefreshBrushes() => OnPropertyChanged(nameof(RowBackground));

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public MainWindow(ServerMonitorService monitor, Action<bool, string> trayUpdater)
    {
        Resources.Add("BoolToVis", new BooleanToVisibilityConverter());
        Resources.Add("StatusBtnLabel", new StatusButtonConverter());

        InitializeComponent();
        _monitor = monitor;
        _vaultClient = new ServerVaultClient(_monitor);
        _trayUpdater = trayUpdater;
        _prefs = ServerMonitorService.LoadUiPrefs();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowTitleBar(this, ThemeService.ResolveIsDark(_prefs.Theme));
        };
        Activated += (_, _) =>
        {
            if (_vaultClient.IsSignedIn)
                _ = _vaultClient.SyncNowAsync();
        };

        ThemeCombo.SelectedIndex = (int)_prefs.Theme;
        UpdateThemeToggleGlyph();
        StartupToggle.IsChecked = ServerMonitorService.IsStartupEnabled();
        ElevationBanner.Visibility = ServerMonitorService.IsElevated() ? Visibility.Collapsed : Visibility.Visible;
        StorageRootBox.Text = _monitor.Config.StorageRoot;
        UserFoldersList.ItemsSource = _userFolderRows;
        PasswordsControl.Initialize(_vaultClient, openQuickPicker: null);
        RefreshVaultAccountUi();
        RefreshDrivesChips();

        Closing += OnClosing;
        _init = false;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _timer.Tick += async (_, _) => await RefreshAsync();
        _timer.Start();

        RefreshFiles();
        _ = RefreshAsync();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }

    private Brush ResBrush(string key, Brush fallback) =>
        TryFindResource(key) as Brush ?? Application.Current.TryFindResource(key) as Brush ?? fallback;

    private void UpdateThemeToggleGlyph()
    {
        var isDark = ThemeService.ResolveIsDark(_prefs.Theme);
        ThemeToggleIcon.Data = Geometry.Parse(isDark
            ? "M12,3 V5 M12,19 V21 M4.22,4.22 L5.64,5.64 M18.36,18.36 L19.78,19.78 M3,12 H5 M19,12 H21 M4.22,19.78 L5.64,18.36 M18.36,5.64 L19.78,4.22 M12,8 A4,4 0 1 0 12,16 A4,4 0 0 0 12,8 Z"
            : "M21,12.79 A9,9 0 1 1 11.21,3 A7,7 0 0 0 21,12.79 Z");
    }

    private void OnQuickThemeToggleClick(object sender, RoutedEventArgs e)
    {
        var next = ThemeService.ResolveIsDark(_prefs.Theme) ? ThemePreference.Light : ThemePreference.Dark;
        _prefs.Theme = next;
        _init = true;
        ThemeCombo.SelectedIndex = (int)next;
        _init = false;
        ServerMonitorService.SaveUiPrefs(_prefs);
        ThemeService.Apply(_prefs.Theme, this);
        UpdateThemeToggleGlyph();
        RenderBreadcrumbs();
        ApplyFilesFilter();
        foreach (var row in _userFolderRows) row.RefreshBrushes();
    }

    private void OnNavChanged(object sender, RoutedEventArgs e)
    {
        if (PanelFiles is null) return;
        PanelFiles.Visibility = NavFilesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelPasswords.Visibility = NavPasswordsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelShares.Visibility = NavSharesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelConnect.Visibility = NavConnectBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelUsers.Visibility = NavUsersBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelActivity.Visibility = NavActivityBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSystem.Visibility = NavSystemBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;

        TopbarTitleText.Text = sender switch
        {
            var s when ReferenceEquals(s, NavFilesBtn) => "Мои файлы",
            var s when ReferenceEquals(s, NavPasswordsBtn) => "Пароли",
            var s when ReferenceEquals(s, NavSharesBtn) => "Общие ссылки",
            var s when ReferenceEquals(s, NavConnectBtn) => "Подключить устройство",
            var s when ReferenceEquals(s, NavUsersBtn) => "Пользователи",
            var s when ReferenceEquals(s, NavActivityBtn) => "Активность и защита",
            _ => "Система и обновления"
        };

        if (NavFilesBtn.IsChecked == true) RefreshFiles();
        if (NavPasswordsBtn.IsChecked == true) RefreshVaultAccountUi();
        if (NavConnectBtn.IsChecked == true) RefreshConnectTab();
    }

    private bool _vaultSwitching;

    private async void RefreshVaultAccountUi()
    {
        if (_lastUsers.Count == 0)
            await RefreshAsync();

        var userNames = _lastUsers.Select(u => u.Username).ToList();
        SyncUserCombo(VaultUserCombo, userNames);

        var selected = VaultUserCombo.SelectedItem as string;
        if (string.IsNullOrWhiteSpace(selected))
        {
            VaultNoUsersCard.Visibility = Visibility.Visible;
            VaultSignedInWrapper.Visibility = Visibility.Collapsed;
            VaultAdminResetBtn.IsEnabled = false;
            return;
        }

        VaultNoUsersCard.Visibility = Visibility.Collapsed;
        VaultSignedInWrapper.Visibility = Visibility.Visible;
        VaultAdminResetBtn.IsEnabled = true;

        await SelectVaultUserAsync(selected);
    }

    private async Task SelectVaultUserAsync(string username)
    {
        if (_vaultSwitching || string.IsNullOrWhiteSpace(username)) return;
        _vaultSwitching = true;
        try
        {
            VaultAccountLabel.Text = $"Загрузка сейфа пользователя {username}...";
            var ok = await _vaultClient.SelectUserAsSuperAdminAsync(username);
            if (!ok)
            {
                VaultAccountLabel.Text = $"Не удалось подключиться к серверу AuraCloud для пользователя {username}.";
                return;
            }

            var st = await _monitor.GetUserVaultStatusAsync(username);
            VaultAccountLabel.Text = st.HasVault
                ? (st.HasRecoveryKey
                    ? $"Активный сейф: {username} (#{st.Revision}) • полный доступ суперадмина"
                    : $"Сейф {username} (#{st.Revision}) • ключ восстановления ещё не привязан (введите мастер-пароль или сбросьте)")
                : $"Пользователь {username} • сейф ещё не создан (задайте стартовый мастер-пароль ниже)";
            PasswordsControl.RefreshState();
        }
        finally
        {
            _vaultSwitching = false;
        }
    }

    private async void OnVaultUserChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_init || NavPasswordsBtn.IsChecked != true) return;
        if (VaultUserCombo.SelectedItem is string uname && !string.IsNullOrWhiteSpace(uname))
            await SelectVaultUserAsync(uname);
    }

    private async void OnVaultAdminResetClick(object sender, RoutedEventArgs e)
    {
        var uname = VaultUserCombo.SelectedItem as string ?? _vaultClient.SignedInUsername;
        if (string.IsNullOrWhiteSpace(uname)) return;

        var res = MessageBox.Show(
            $"Сбросить сейф паролей пользователя «{uname}»?\nВсе сохранённые пароли этого пользователя будут удалены (резервная копия останется в vault_backups на сервере).",
            "Сброс сейфа пользователя",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        await _vaultClient.ResetCurrentUserVaultAsync();
        await SelectVaultUserAsync(uname);
    }

    private async void OnManualRefreshClick(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
        if (NavFilesBtn.IsChecked == true) RefreshFiles();
    }

    private void RefreshDrivesChips()
    {
        try
        {
            var chips = ServerMonitorService.GetReadyDrives()
                .Select(d => new DriveChipItem(d.Root, $"{d.Label} • {ServerMonitorService.FormatBytes(d.FreeBytes)} своб."))
                .ToList();
            DrivesChipList.ItemsSource = chips;
        }
        catch { }
    }

    private async Task RefreshAsync()
    {
        try
        {
            var snap = await _monitor.CollectAsync();
            _lastVersion = snap.ServerVersion == "—" ? "1.0.0" : snap.ServerVersion;
            TopbarVersionText.Text = $"v{_lastVersion}";
            SystemVersionTileText.Text = $"v{_lastVersion}";

            var allOk = snap.PortalHealthy && snap.SftpGoHealthy && snap.CaddyRunning;
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, allOk ? "SuccessBrush" : "WarningBrush");
            SidebarStatusText.Text = allOk ? "Сервер работает" : "Требует внимания";
            SidebarSubText.Text = $"v{_lastVersion} • {snap.UpdatedAt:HH:mm:ss}";

            SystemStatusPill.SetResourceReference(Border.BackgroundProperty, snap.SftpGoHealthy ? "SuccessBgBrush" : "DangerBgBrush");
            SystemStatusPillText.SetResourceReference(TextBlock.ForegroundProperty, snap.SftpGoHealthy ? "SuccessBrush" : "DangerBrush");
            SystemStatusPillText.Text = snap.SftpGoHealthy ? "Работает" : "Не отвечает";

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
                var pct = Math.Clamp((double)used / snap.DiskTotalBytes * 100.0, 0, 100);
                DiskProgress.Value = pct;
                SidebarDiskProgress.Value = pct;
                var multi = snap.Disks.Count > 1;
                SidebarDiskTitle.Text = multi ? $"Диски ({snap.Disks.Count})" : "Диск сервера";
                DiskStatTitleText.Text = multi ? $"Свободно на дисках ({snap.Disks.Count})" : "Свободно на сервере";
                SidebarDiskText.Text = $"Свободно {ServerMonitorService.FormatBytes(snap.DiskFreeBytes)}";
                DiskStatValueText.Text = $"{ServerMonitorService.FormatBytes(snap.DiskFreeBytes)} из {ServerMonitorService.FormatBytes(snap.DiskTotalBytes)}";
                DiskUsageText.Text = $"Корень: {_monitor.Config.StorageRoot}";

                SidebarDisksList.ItemsSource = multi ? snap.Disks : null;
                SidebarDisksList.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
                SystemDisksList.ItemsSource = multi ? snap.Disks : null;
                SystemDisksList.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
            }
            else
            {
                SidebarDiskTitle.Text = "Диск сервера";
                DiskStatTitleText.Text = "Свободно на сервере";
                SidebarDiskText.Text = "—";
                DiskStatValueText.Text = "—";
                DiskUsageText.Text = $"Корень: {_monitor.Config.StorageRoot}";
                SidebarDisksList.Visibility = Visibility.Collapsed;
                SystemDisksList.Visibility = Visibility.Collapsed;
            }

            if (!StorageRootBox.IsKeyboardFocusWithin && string.IsNullOrWhiteSpace(StorageRootBox.Text))
                StorageRootBox.Text = _monitor.Config.StorageRoot;

            ConnsHeader.Text = $"Активные подключения ({snap.Connections.Count})";
            ConnectionsList.ItemsSource = snap.Connections;
            NoConnsText.Visibility = snap.Connections.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            BansHeader.Text = $"Блокировки IP (Defender: {snap.DefenderBans.Count})";
            BansList.ItemsSource = snap.DefenderBans;
            NoBansText.Visibility = snap.DefenderBans.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            _lastUsers = snap.Users;
            UsersList.ItemsSource = snap.Users;
            NoUsersText.Visibility = snap.Users.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SyncUserFolderRows(snap.Users);

            var userNames = snap.Users.Select(u => u.Username).ToList();
            SyncUserCombo(ShareUserCombo, userNames);
            SyncUserCombo(ConnectUserCombo, userNames);
            SyncUserCombo(VaultUserCombo, userNames);

            SharesHeader.Text = $"Активные ссылки ({snap.Shares.Count})";
            SharesList.ItemsSource = snap.Shares;
            NoSharesText.Visibility = snap.Shares.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (!string.IsNullOrEmpty(snap.LogTail) && LogBox.Text != snap.LogTail)
            {
                LogBox.Text = snap.LogTail;
                LogBox.ScrollToEnd();
            }

            if (NavConnectBtn.IsChecked == true)
                RefreshConnectTab();
        }
        catch (Exception ex)
        {
            WarningBanner.Visibility = Visibility.Visible;
            WarningBannerText.Text = ex.Message;
        }
    }

    private void SyncUserFolderRows(List<ServerUserItem> users, bool forceReset = false)
    {
        if (!forceReset && _userFolderRows.Count == users.Count &&
            _userFolderRows.Select(r => r.Username).SequenceEqual(users.Select(u => u.Username), StringComparer.OrdinalIgnoreCase))
        {
            // Preserve user's unsaved edits while updating clean rows
            foreach (var u in users)
            {
                var row = _userFolderRows.FirstOrDefault(r => string.Equals(r.Username, u.Username, StringComparison.OrdinalIgnoreCase));
                if (row is not null)
                {
                    if (!row.IsDirty && !string.Equals(row.OriginalHomeDir, u.HomeDir, StringComparison.Ordinal))
                    {
                        row.OriginalHomeDir = u.HomeDir;
                        row.DraftHomeDir = u.HomeDir;
                    }
                    row.VirtualFolders = u.VirtualFolders.ToList();
                    row.RefreshVfsBindings();
                }
            }
            return;
        }

        _userFolderRows.Clear();
        foreach (var u in users)
        {
            _userFolderRows.Add(new UserFolderRowVm
            {
                Username = u.Username,
                IsPortalAdmin = u.IsPortalAdmin,
                PermissionsLabel = u.PermissionsLabel,
                Description = u.Description ?? "",
                OriginalHomeDir = u.HomeDir,
                DraftHomeDir = u.HomeDir,
                VirtualFolders = u.VirtualFolders.ToList()
            });
        }
        NoUserFoldersText.Visibility = _userFolderRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SyncUserCombo(ComboBox combo, List<string> userNames)
    {
        var prev = combo.SelectedItem as string;
        if (userNames.SequenceEqual(combo.Items.OfType<string>())) return;
        combo.ItemsSource = userNames;
        if (!string.IsNullOrEmpty(prev) && userNames.Contains(prev))
            combo.SelectedItem = prev;
        else if (userNames.Count > 0)
            combo.SelectedIndex = 0;
    }

    // --- Per-User Folder Assignment & Default Storage Root ---
    private void OnDriveChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string root })
            StorageRootBox.Text = root;
    }

    private void OnBrowseStorageRootClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Выберите корень хранилища по умолчанию",
            InitialDirectory = Directory.Exists(StorageRootBox.Text) ? StorageRootBox.Text : _monitor.Config.StorageRoot
        };
        if (dlg.ShowDialog(this) == true)
            StorageRootBox.Text = dlg.FolderName;
    }

    private void OnAssignRootAllClick(object sender, RoutedEventArgs e)
    {
        var root = StorageRootBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(root)) return;
        foreach (var row in _userFolderRows)
            row.DraftHomeDir = root;
    }

    private void OnAssignSubfoldersAllClick(object sender, RoutedEventArgs e)
    {
        var root = StorageRootBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(root)) return;
        foreach (var row in _userFolderRows)
            row.DraftHomeDir = Path.Combine(root, row.Username);
    }

    private void OnBrowseUserFolderRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: UserFolderRowVm row }) return;
        var initial = Directory.Exists(row.DraftHomeDir)
            ? row.DraftHomeDir
            : Directory.Exists(StorageRootBox.Text) ? StorageRootBox.Text : _monitor.Config.StorageRoot;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"Выберите папку для пользователя «{row.Username}»",
            InitialDirectory = initial
        };
        if (dlg.ShowDialog(this) == true)
            row.DraftHomeDir = dlg.FolderName;
    }

    private void OnResetUserFolderRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: UserFolderRowVm row }) return;
        var root = string.IsNullOrWhiteSpace(StorageRootBox.Text) ? _monitor.Config.StorageRoot : StorageRootBox.Text.Trim();
        row.DraftHomeDir = Path.Combine(root, row.Username);
    }

    private async void OnEditUserVfsRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: UserFolderRowVm row }) return;
        var user = _lastUsers.FirstOrDefault(u => string.Equals(u.Username, row.Username, StringComparison.OrdinalIgnoreCase));
        if (user is null) return;

        var dlg = new UserEditorWindow(_monitor, user, ThemeService.ResolveIsDark(_prefs.Theme)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var snap = await _monitor.CollectAsync();
            SyncUserFolderRows(snap.Users, forceReset: true);
            await RefreshAsync();
        }
    }

    private void OnRemoveUserVfsBranchClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: VirtualFolderEntry entry }) return;
        foreach (var row in _userFolderRows)
        {
            if (row.VirtualFolders.Remove(entry))
            {
                row.VirtualFolders = new List<VirtualFolderEntry>(row.VirtualFolders);
                row.VfsDirty = true;
                row.RefreshVfsBindings();
                break;
            }
        }
    }

    private async void OnSaveUserFoldersClick(object sender, RoutedEventArgs e)
    {
        StorageFeedbackText.Visibility = Visibility.Collapsed;
        SaveUserFoldersBtn.IsEnabled = false;
        try
        {
            var assignments = _userFolderRows.Select(r => (r.Username, r.DraftHomeDir, r.VfsDirty ? r.VirtualFolders : (List<VirtualFolderEntry>?)null)).ToList();
            var defaultRoot = StorageRootBox.Text.Trim();
            var updated = await _monitor.SaveUserFoldersAsync(assignments, string.IsNullOrWhiteSpace(defaultRoot) ? null : defaultRoot);

            StorageRootBox.Text = _monitor.Config.StorageRoot;
            _currentRelPath = "/";
            RefreshDrivesChips();
            StorageFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            StorageFeedbackText.Text = updated > 0
                ? $"Папки пользователей сохранены (обновлено учётных записей: {updated})."
                : $"Настройки хранилища сохранены: {_monitor.Config.StorageRoot}.";
            StorageFeedbackText.Visibility = Visibility.Visible;

            var snapUsers = await _monitor.CollectAsync();
            SyncUserFolderRows(snapUsers.Users, forceReset: true);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StorageFeedbackText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            StorageFeedbackText.Text = $"Ошибка: {ex.Message}";
            StorageFeedbackText.Visibility = Visibility.Visible;
        }
        finally
        {
            SaveUserFoldersBtn.IsEnabled = true;
        }
    }

    // --- Connect Device Tab ---
    private void OnConnectUserChanged(object sender, SelectionChangedEventArgs e) => RefreshConnectTab();

    private void RefreshConnectTab()
    {
        var uname = ConnectUserCombo.SelectedItem as string
            ?? _lastUsers.FirstOrDefault(u => u.IsPortalAdmin)?.Username
            ?? _lastUsers.FirstOrDefault()?.Username
            ?? "admin";

        (_connectUrl, _connectJson) = _monitor.BuildConnectProfileForUser(uname);

        var webWan = string.IsNullOrWhiteSpace(_monitor.Config.PublicWebUrl) ? _monitor.Config.ListenUrl : _monitor.Config.PublicWebUrl;
        var lanHost = _monitor.ResolveLanHost();
        var sftpWan = $"{(string.IsNullOrWhiteSpace(_monitor.Config.PublicSftpHost) ? new Uri(webWan).Host : _monitor.Config.PublicSftpHost)}:{_monitor.Config.PublicSftpPort}";
        var sftpLan = string.IsNullOrWhiteSpace(lanHost) ? "не определён" : $"{lanHost}:{_monitor.Config.PublicSftpPort}";

        _connectSftp = sftpWan;
        _connectDav = string.IsNullOrWhiteSpace(_monitor.Config.PublicWebDavUrl) ? webWan : _monitor.Config.PublicWebDavUrl;
        _connectLan = sftpLan;

        ConnectTabUserText.Text = uname;
        ConnectTabSftpText.Text = _connectSftp;
        ConnectTabDavText.Text = _connectDav;
        ConnectTabLanText.Text = _connectLan;
        ConnectTabQrImage.Source = ConnectDeviceWindow.RenderQrDrawing(_connectUrl);
    }

    private void OnConnectTabCopyUrlClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_connectUrl)) RefreshConnectTab();
        Clipboard.SetText(_connectUrl);
        ConnectTabFeedbackText.Text = "Ссылка auracloud:// скопирована в буфер обмена.";
        ConnectTabFeedbackText.Visibility = Visibility.Visible;
    }

    private void OnConnectTabSaveFileClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_connectJson)) RefreshConnectTab();
        var uname = ConnectTabUserText.Text;
        var dlg = new SaveFileDialog
        {
            FileName = $"auracloud-{uname}.auracloud",
            Filter = "Профиль AuraCloud (*.auracloud)|*.auracloud|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, _connectJson);
            ConnectTabFeedbackText.Text = $"Файл профиля сохранён: {Path.GetFileName(dlg.FileName)}";
            ConnectTabFeedbackText.Visibility = Visibility.Visible;
        }
    }

    private void OnCopyConnectFieldClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag }) return;
        var val = tag switch
        {
            "user" => ConnectTabUserText.Text,
            "sftp" => _connectSftp,
            "dav" => _connectDav,
            "lan" => _connectLan,
            _ => ""
        };
        if (string.IsNullOrWhiteSpace(val)) return;
        Clipboard.SetText(val);
        ConnectTabFeedbackText.Text = $"Скопировано: {val}";
        ConnectTabFeedbackText.Visibility = Visibility.Visible;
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
            Application.Current.Shutdown();
        }
        catch { }
    }

    private async void OnStartServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "start");
    private async void OnStopServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "stop");
    private async void OnRestartServiceClick(object sender, RoutedEventArgs e) => await RunServiceAction(sender, "restart");

    private async Task RunServiceAction(object sender, string action)
    {
        if (sender is not Button { Tag: string svcName }) return;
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
        if (sender is not Button { Tag: string idOrIp }) return;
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

    private void OnConnectUserDeviceClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ServerUserItem user })
        {
            var dlg = new ConnectDeviceWindow(_monitor, user.Username) { Owner = this };
            ThemeService.Apply(_prefs.Theme, dlg);
            dlg.ShowDialog();
        }
    }

    // --- Files (Windows Explorer + Web parity) ---
    private void NavigateFiles(string rawPath, bool pushHistory = true)
    {
        var clean = string.IsNullOrWhiteSpace(rawPath) ? "/" : rawPath.Replace('\\', '/').Trim();
        if (!clean.StartsWith('/')) clean = "/" + clean;
        if (pushHistory && !string.Equals(clean, _currentRelPath, StringComparison.OrdinalIgnoreCase))
        {
            if (_navHistoryIdx < _navHistory.Count - 1)
                _navHistory.RemoveRange(_navHistoryIdx + 1, _navHistory.Count - _navHistoryIdx - 1);
            _navHistory.Add(clean);
            _navHistoryIdx = _navHistory.Count - 1;
        }
        _currentRelPath = clean;
        _selectedPaths.Clear();
        _lastAnchorPath = null;
        RefreshFiles();
    }

    private void RefreshFiles()
    {
        FilesErrorBanner.Visibility = Visibility.Collapsed;
        try
        {
            var query = FilesSearchBox?.Text.Trim();
            var (normRel, entries) = _monitor.ListStorageEntries(_currentRelPath, string.IsNullOrEmpty(query) ? null : query);
            _currentRelPath = normRel;
            _allFiles = entries;

            FilesBackBtn.IsEnabled = _navHistoryIdx > 0;
            FilesFwdBtn.IsEnabled = _navHistoryIdx < _navHistory.Count - 1;
            FilesUpBtn.IsEnabled = normRel != "/";

            RenderBreadcrumbs();
            ApplyFilesFilter();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void RenderBreadcrumbs()
    {
        var primary = ResBrush("TextPrimaryBrush", Brushes.White);
        var secondary = ResBrush("TextSecondaryBrush", Brushes.Gray);
        var parts = _currentRelPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<BreadcrumbItem>
        {
            new()
            {
                Name = "Корень",
                VirtualPath = "/",
                ShowSeparator = false,
                LabelWeight = parts.Length == 0 ? FontWeights.SemiBold : FontWeights.Normal,
                LabelBrush = parts.Length == 0 ? primary : secondary
            }
        };

        for (int i = 0; i < parts.Length; i++)
        {
            var vp = "/" + string.Join("/", parts.Take(i + 1));
            var isLast = i == parts.Length - 1;
            list.Add(new BreadcrumbItem
            {
                Name = parts[i],
                VirtualPath = vp,
                ShowSeparator = true,
                LabelWeight = isLast ? FontWeights.SemiBold : FontWeights.Normal,
                LabelBrush = isLast ? primary : secondary
            });
        }
        BreadcrumbsList.ItemsSource = list;
    }

    private void ApplyFilesFilter()
    {
        var dirOrdered = _allFiles.OrderByDescending(i => i.IsDir);
        IOrderedEnumerable<StorageEntryItem> fullOrdered = (_sortField, _sortAsc) switch
        {
            ("size", true) => dirOrdered.ThenBy(i => i.IsDir ? 0L : i.SizeBytes),
            ("size", false) => dirOrdered.ThenByDescending(i => i.IsDir ? 0L : i.SizeBytes),
            ("date", true) => dirOrdered.ThenBy(i => i.ModifiedUtc),
            ("date", false) => dirOrdered.ThenByDescending(i => i.ModifiedUtc),
            ("name", false) => dirOrdered.ThenByDescending(i => i.Name, StringComparer.OrdinalIgnoreCase),
            _ => dirOrdered.ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
        };
        var ordered = fullOrdered.ToList();

        var accent = ResBrush("AccentBrush", Brushes.DeepSkyBlue);
        var accentSubtle = ResBrush("AccentSubtleBrush", Brushes.LightBlue);
        var secondary = ResBrush("TextSecondaryBrush", Brushes.Gray);
        var borderSubtle = ResBrush("BorderSubtleBrush", Brushes.DimGray);
        var bgInput = ResBrush("BgInputBrush", Brushes.Black);

        var cutSet = _fileClipboard?.IsCut == true
            ? _fileClipboard.Value.Items.Select(x => x.FullPath).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _visibleFileRows = ordered.Select(item =>
        {
            var sel = _selectedPaths.Contains(item.VirtualPath);
            var isCut = cutSet.Contains(item.FullPath);
            return new FileRowVm
            {
                Entry = item,
                IsSelected = sel,
                RowOpacity = isCut ? 0.52 : 1.0,
                RowBackground = sel ? accentSubtle : Brushes.Transparent,
                TileBackground = sel ? accentSubtle : bgInput,
                TileBorderBrush = sel ? accent : borderSubtle,
                IconBrush = item.IsDir ? accent : secondary
            };
        }).ToList();

        FilesList.ItemsSource = _visibleFileRows;
        FilesGridList.ItemsSource = _visibleFileRows;

        var empty = _visibleFileRows.Count == 0;
        NoFilesText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        FilesList.Visibility = !_isGridView && !empty ? Visibility.Visible : Visibility.Collapsed;
        FilesGridList.Visibility = _isGridView && !empty ? Visibility.Visible : Visibility.Collapsed;
        FilesTableHeader.Visibility = !_isGridView ? Visibility.Visible : Visibility.Collapsed;

        FilesSelectAllCheck.IsChecked = _visibleFileRows.Count > 0 && _selectedPaths.Count == _visibleFileRows.Count;

        UpdateCommandBarAndStatus();
    }

    private void UpdateCommandBarAndStatus()
    {
        var selectedItems = GetSelectedEntries();
        var hasSel = selectedItems.Count > 0;
        FilesCopyBtn.Visibility = hasSel ? Visibility.Visible : Visibility.Collapsed;
        FilesCutBtn.Visibility = hasSel ? Visibility.Visible : Visibility.Collapsed;
        FilesRenameBtn.Visibility = selectedItems.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        FilesDeleteBtn.Visibility = hasSel ? Visibility.Visible : Visibility.Collapsed;

        if (_fileClipboard is { Items.Count: > 0 } cb)
        {
            FilesPasteBtn.Visibility = Visibility.Visible;
            FilesPasteBtn.Content = $"Вставить ({cb.Items.Count})";
        }
        else
        {
            FilesPasteBtn.Visibility = Visibility.Collapsed;
        }

        var totalBytes = selectedItems.Where(i => !i.IsDir).Sum(i => i.SizeBytes);
        FilesStatusText.Text = hasSel
            ? $"Элементов: {_visibleFileRows.Count} · Выбрано: {selectedItems.Count}{(totalBytes > 0 ? $" ({ServerMonitorService.FormatBytes(totalBytes)})" : "")}"
            : $"Элементов: {_visibleFileRows.Count}";
    }

    private List<StorageEntryItem> GetSelectedEntries() =>
        _visibleFileRows.Where(r => _selectedPaths.Contains(r.Entry.VirtualPath)).Select(r => r.Entry).ToList();

    private void OnFilesSearchChanged(object sender, TextChangedEventArgs e) => RefreshFiles();

    private void OnFilesRefreshClick(object sender, RoutedEventArgs e) => RefreshFiles();

    private void OnFilesBackClick(object sender, RoutedEventArgs e)
    {
        if (_navHistoryIdx <= 0) return;
        _navHistoryIdx--;
        NavigateFiles(_navHistory[_navHistoryIdx], pushHistory: false);
    }

    private void OnFilesForwardClick(object sender, RoutedEventArgs e)
    {
        if (_navHistoryIdx >= _navHistory.Count - 1) return;
        _navHistoryIdx++;
        NavigateFiles(_navHistory[_navHistoryIdx], pushHistory: false);
    }

    private void OnFilesUpClick(object sender, RoutedEventArgs e)
    {
        if (_currentRelPath == "/") return;
        var trimmed = _currentRelPath.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        NavigateFiles(idx <= 0 ? "/" : trimmed[..idx]);
    }

    private void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string vp })
            NavigateFiles(vp);
    }

    private void OnEditAddressClick(object sender, RoutedEventArgs e)
    {
        AddressBarView.Visibility = Visibility.Collapsed;
        AddressEditBox.Text = _currentRelPath;
        AddressEditBox.Visibility = Visibility.Visible;
        AddressEditBox.Focus();
        AddressEditBox.SelectAll();
    }

    private void OnAddressEditKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var target = AddressEditBox.Text;
            AddressEditBox.Visibility = Visibility.Collapsed;
            AddressBarView.Visibility = Visibility.Visible;
            NavigateFiles(target);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            AddressEditBox.Visibility = Visibility.Collapsed;
            AddressBarView.Visibility = Visibility.Visible;
        }
    }

    private void OnAddressEditLostFocus(object sender, RoutedEventArgs e)
    {
        AddressEditBox.Visibility = Visibility.Collapsed;
        AddressBarView.Visibility = Visibility.Visible;
    }

    private void OnSortColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string field }) return;
        if (_sortField == field) _sortAsc = !_sortAsc;
        else { _sortField = field; _sortAsc = true; }

        var arrow = _sortAsc ? " ▲" : " ▼";
        SortNameHeader.Content = _sortField == "name" ? $"Имя{arrow}" : "Имя";
        SortSizeHeader.Content = _sortField == "size" ? $"Размер{arrow}" : "Размер";
        SortDateHeader.Content = _sortField == "date" ? $"Изменён{arrow}" : "Изменён";
        ApplyFilesFilter();
    }

    private void OnToggleFilesViewModeClick(object sender, RoutedEventArgs e)
    {
        _isGridView = !_isGridView;
        FilesViewModeIcon.Data = Geometry.Parse(_isGridView
            ? "M8,6 H21 M8,12 H21 M8,18 H21 M3,6 H3.01 M3,12 H3.01 M3,18 H3.01"
            : "M3,3 H10 V10 H3 Z M14,3 H21 V10 H14 Z M3,14 H10 V21 H3 Z M14,14 H21 V21 H14 Z");
        ApplyFilesFilter();
    }

    private void OnFilesSelectAllClick(object sender, RoutedEventArgs e)
    {
        if (_selectedPaths.Count == _visibleFileRows.Count && _visibleFileRows.Count > 0)
            _selectedPaths.Clear();
        else
            foreach (var r in _visibleFileRows) _selectedPaths.Add(r.Entry.VirtualPath);
        ApplyFilesFilter();
    }

    private void OnFileItemCheckboxClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not CheckBox { Tag: FileRowVm vm }) return;
        if (!_selectedPaths.Add(vm.Entry.VirtualPath))
            _selectedPaths.Remove(vm.Entry.VirtualPath);
        _lastAnchorPath = vm.Entry.VirtualPath;
        ApplyFilesFilter();
    }

    private void OnFileItemMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement { DataContext: FileRowVm vm }) return;

        if (e.ClickCount >= 2)
        {
            _fileDragStartPoint = null;
            _fileDragSource = null;
            OpenFileEntry(vm.Entry);
            return;
        }

        _fileDragStartPoint = e.GetPosition(this);
        _fileDragSource = vm.Entry;

        var mods = Keyboard.Modifiers;
        if ((mods & ModifierKeys.Shift) != 0 && !string.IsNullOrEmpty(_lastAnchorPath))
        {
            var idxA = _visibleFileRows.FindIndex(r => string.Equals(r.Entry.VirtualPath, _lastAnchorPath, StringComparison.OrdinalIgnoreCase));
            var idxB = _visibleFileRows.FindIndex(r => string.Equals(r.Entry.VirtualPath, vm.Entry.VirtualPath, StringComparison.OrdinalIgnoreCase));
            if (idxA >= 0 && idxB >= 0)
            {
                if ((mods & ModifierKeys.Control) == 0) _selectedPaths.Clear();
                var (from, to) = idxA <= idxB ? (idxA, idxB) : (idxB, idxA);
                for (int i = from; i <= to; i++) _selectedPaths.Add(_visibleFileRows[i].Entry.VirtualPath);
                ApplyFilesFilter();
                return;
            }
        }

        if ((mods & ModifierKeys.Control) != 0)
        {
            if (!_selectedPaths.Add(vm.Entry.VirtualPath))
                _selectedPaths.Remove(vm.Entry.VirtualPath);
            _lastAnchorPath = vm.Entry.VirtualPath;
        }
        else
        {
            if (!_selectedPaths.Contains(vm.Entry.VirtualPath) || _selectedPaths.Count <= 1)
            {
                _selectedPaths.Clear();
                _selectedPaths.Add(vm.Entry.VirtualPath);
                _lastAnchorPath = vm.Entry.VirtualPath;
                ApplyFilesFilter();
            }
            return;
        }
        ApplyFilesFilter();
    }

    private void OnFileItemMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _fileDragStartPoint is null || _fileDragSource is null)
            return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _fileDragStartPoint.Value.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _fileDragStartPoint.Value.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        var batch = _selectedPaths.Contains(_fileDragSource.VirtualPath) && _selectedPaths.Count > 0
            ? GetSelectedEntries()
            : new List<StorageEntryItem> { _fileDragSource };

        _fileDragStartPoint = null;
        _fileDragSource = null;

        if (batch.Count == 0) return;
        var data = new System.Windows.DataObject("AuraCloudInternalMove", batch.Select(x => x.FullPath).ToArray());
        DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move);
    }

    private static bool CanDropInternalToDir(string[]? sourceFullPaths, string targetFullDir)
    {
        if (sourceFullPaths is null || sourceFullPaths.Length == 0) return false;
        var targetNorm = Path.GetFullPath(targetFullDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return sourceFullPaths.All(raw =>
        {
            var srcNorm = Path.GetFullPath(raw).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return !string.Equals(srcNorm, targetNorm, StringComparison.OrdinalIgnoreCase) &&
                   !targetNorm.StartsWith(srcNorm + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        });
    }

    private void OnFileTargetDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileRowVm vm } || !vm.Entry.IsDir)
            return;

        if (e.Data.GetDataPresent("AuraCloudInternalMove"))
        {
            var paths = e.Data.GetData("AuraCloudInternalMove") as string[];
            e.Effects = CanDropInternalToDir(paths, vm.Entry.FullPath) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnFileTargetDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FileRowVm vm } || !vm.Entry.IsDir)
            return;

        HandleDropToVirtualFolder(e, vm.Entry.VirtualPath, vm.Entry.FullPath);
    }

    private void OnBreadcrumbDragOver(object sender, DragEventArgs e)
    {
        if (sender is not Button { Tag: string targetVirt }) return;
        if (string.Equals(targetVirt, _currentRelPath, StringComparison.OrdinalIgnoreCase))
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (e.Data.GetDataPresent("AuraCloudInternalMove"))
        {
            var paths = e.Data.GetData("AuraCloudInternalMove") as string[];
            var targetFull = _monitor.ResolveSafeStoragePath(targetVirt);
            e.Effects = CanDropInternalToDir(paths, targetFull) ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        }
        else if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnBreadcrumbDrop(object sender, DragEventArgs e)
    {
        if (sender is not Button { Tag: string targetVirt }) return;
        var targetFull = _monitor.ResolveSafeStoragePath(targetVirt);
        HandleDropToVirtualFolder(e, targetVirt, targetFull);
    }

    private void HandleDropToVirtualFolder(DragEventArgs e, string targetVirt, string targetFull)
    {
        FilesDropOverlay.Visibility = Visibility.Collapsed;
        try
        {
            if (e.Data.GetDataPresent("AuraCloudInternalMove"))
            {
                e.Handled = true;
                var paths = e.Data.GetData("AuraCloudInternalMove") as string[];
                if (!CanDropInternalToDir(paths, targetFull)) return;
                _monitor.TransferStorageEntries(paths!, targetVirt, move: true);
                _selectedPaths.Clear();
                RefreshFiles();
            }
            else if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Handled = true;
                if (e.Data.GetData(DataFormats.FileDrop) is string[] dropped && dropped.Length > 0)
                {
                    _monitor.CopyFilesToStorage(targetVirt, dropped);
                    RefreshFiles();
                }
            }
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesBlankMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource == sender || e.OriginalSource is StackPanel or Grid)
        {
            _selectedPaths.Clear();
            ApplyFilesFilter();
        }
    }

    private void OnFileItemRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement el || el.DataContext is not FileRowVm vm) return;
        if (!_selectedPaths.Contains(vm.Entry.VirtualPath))
        {
            _selectedPaths.Clear();
            _selectedPaths.Add(vm.Entry.VirtualPath);
            _lastAnchorPath = vm.Entry.VirtualPath;
            ApplyFilesFilter();
        }
        OpenItemContextMenu(vm.Entry, el);
    }

    private void OnFileItemMenuButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is not Button { Tag: FileRowVm vm } btn) return;
        OpenItemContextMenu(vm.Entry, btn);
    }

    private void OnFilesBlankRightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        var menu = new ContextMenu { Style = FindResource("ThemedContextMenuStyle") as Style };
        if (_fileClipboard is { Items.Count: > 0 } cb)
        {
            var pasteItem = new MenuItem { Header = $"Вставить ({cb.Items.Count})", InputGestureText = "Ctrl+V" };
            pasteItem.Click += (_, _) => ExecutePaste();
            menu.Items.Add(pasteItem);
        }
        var mkdirItem = new MenuItem { Header = "Новая папка" };
        mkdirItem.Click += (_, _) => OnFilesNewFolderClick(this, new RoutedEventArgs());
        menu.Items.Add(mkdirItem);

        var refreshItem = new MenuItem { Header = "Обновить" };
        refreshItem.Click += (_, _) => RefreshFiles();
        menu.Items.Add(refreshItem);

        menu.PlacementTarget = FilesTableContainer;
        menu.IsOpen = true;
    }

    private void OpenItemContextMenu(StorageEntryItem item, UIElement target)
    {
        var menu = new ContextMenu { Style = FindResource("ThemedContextMenuStyle") as Style };
        var sel = GetSelectedEntries();
        var batch = sel.Count > 1 && _selectedPaths.Contains(item.VirtualPath) ? sel : new List<StorageEntryItem> { item };

        var openMi = new MenuItem { Header = "Открыть", InputGestureText = "Enter" };
        openMi.Click += (_, _) => OpenFileEntry(item);
        menu.Items.Add(openMi);

        var explorerMi = new MenuItem { Header = "Показать в Проводнике Windows" };
        explorerMi.Click += (_, _) =>
        {
            if (File.Exists(item.FullPath))
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{item.FullPath}\"", UseShellExecute = true });
            else if (Directory.Exists(item.FullPath))
                Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = item.FullPath, UseShellExecute = true });
        };
        menu.Items.Add(explorerMi);

        var shareMi = new MenuItem { Header = "Поделиться ссылкой" };
        shareMi.Click += (_, _) =>
        {
            SharePathBox.Text = item.VirtualPath;
            ShareNameBox.Text = item.Name;
            SharesFeedbackText.Text = "";
            SharesCreateCard.Visibility = Visibility.Visible;
            NavSharesBtn.IsChecked = true;
        };
        menu.Items.Add(shareMi);
        menu.Items.Add(new Separator());

        var copyMi = new MenuItem { Header = "Копировать", InputGestureText = "Ctrl+C" };
        copyMi.Click += (_, _) => { _fileClipboard = (false, batch); UpdateCommandBarAndStatus(); };
        menu.Items.Add(copyMi);

        var cutMi = new MenuItem { Header = "Вырезать", InputGestureText = "Ctrl+X" };
        cutMi.Click += (_, _) => { _fileClipboard = (true, batch); ApplyFilesFilter(); };
        menu.Items.Add(cutMi);

        if (batch.Count == 1)
        {
            var renMi = new MenuItem { Header = "Переименовать", InputGestureText = "F2" };
            renMi.Click += (_, _) => StartRenameItem(item);
            menu.Items.Add(renMi);
        }

        menu.Items.Add(new Separator());
        var delMi = new MenuItem
        {
            Header = batch.Count > 1 ? $"Удалить ({batch.Count})" : "Удалить",
            InputGestureText = "Del",
            Foreground = ResBrush("DangerBrush", Brushes.IndianRed)
        };
        delMi.Click += (_, _) => DeleteEntries(batch);
        menu.Items.Add(delMi);

        menu.PlacementTarget = target;
        menu.IsOpen = true;
    }

    private void OpenFileEntry(StorageEntryItem item)
    {
        if (item.IsDir)
        {
            NavigateFiles(item.VirtualPath);
            return;
        }
        try
        {
            if (File.Exists(item.FullPath))
                Process.Start(new ProcessStartInfo { FileName = item.FullPath, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFileOpenButtonClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: FileRowVm vm })
            OpenFileEntry(vm.Entry);
    }

    private void OnFilesNewFolderClick(object sender, RoutedEventArgs e)
    {
        RenameBar.Visibility = Visibility.Collapsed;
        NewFolderNameBox.Text = "";
        NewFolderBar.Visibility = Visibility.Visible;
        NewFolderNameBox.Focus();
    }

    private void OnNewFolderBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OnCreateFolderConfirmClick(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; OnCreateFolderCancelClick(sender, e); }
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

    private void OnFilesUploadFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку для добавления в облако" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            _monitor.CopyFilesToStorage(_currentRelPath, new[] { dlg.FolderName });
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

    private void OnFilesCopySelectedClick(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedEntries();
        if (sel.Count == 0) return;
        _fileClipboard = (false, sel);
        UpdateCommandBarAndStatus();
    }

    private void OnFilesCutSelectedClick(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedEntries();
        if (sel.Count == 0) return;
        _fileClipboard = (true, sel);
        ApplyFilesFilter();
    }

    private void OnFilesPasteClick(object sender, RoutedEventArgs e) => ExecutePaste();

    private void ExecutePaste()
    {
        if (_fileClipboard is not { Items.Count: > 0 } cb) return;
        try
        {
            _monitor.TransferStorageEntries(cb.Items.Select(i => i.FullPath), _currentRelPath, cb.IsCut);
            if (cb.IsCut) _fileClipboard = null;
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesRenameSelectedClick(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedEntries();
        if (sel.Count == 1) StartRenameItem(sel[0]);
    }

    private void StartRenameItem(StorageEntryItem item)
    {
        NewFolderBar.Visibility = Visibility.Collapsed;
        _renamingItem = item;
        RenameBox.Text = item.Name;
        RenameBar.Visibility = Visibility.Visible;
        RenameBox.Focus();
        RenameBox.SelectAll();
    }

    private void OnRenameBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; OnRenameConfirmClick(sender, e); }
        else if (e.Key == Key.Escape) { e.Handled = true; OnRenameCancelClick(sender, e); }
    }

    private void OnRenameCancelClick(object sender, RoutedEventArgs e)
    {
        _renamingItem = null;
        RenameBar.Visibility = Visibility.Collapsed;
    }

    private void OnRenameConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_renamingItem is null) return;
        try
        {
            _monitor.RenameStorageEntry(_renamingItem.FullPath, RenameBox.Text);
            _renamingItem = null;
            RenameBar.Visibility = Visibility.Collapsed;
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesDeleteSelectedClick(object sender, RoutedEventArgs e)
    {
        var sel = GetSelectedEntries();
        if (sel.Count > 0) DeleteEntries(sel);
    }

    private void DeleteEntries(List<StorageEntryItem> entries)
    {
        var msg = entries.Count == 1
            ? $"Удалить «{entries[0].Name}» с диска сервера?"
            : $"Удалить выбранные объекты ({entries.Count} шт.) с диска сервера?";
        var res = MessageBox.Show(this, msg, "Подтверждение удаления", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            foreach (var item in entries)
                _monitor.DeleteStorageEntry(item.FullPath);
            _selectedPaths.Clear();
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            FilesDropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnFilesDragLeave(object sender, DragEventArgs e)
    {
        FilesDropOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnFilesDrop(object sender, DragEventArgs e)
    {
        FilesDropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] dropped || dropped.Length == 0) return;

        try
        {
            _monitor.CopyFilesToStorage(_currentRelPath, dropped);
            RefreshFiles();
        }
        catch (Exception ex)
        {
            FilesErrorBanner.Visibility = Visibility.Visible;
            FilesErrorText.Text = ex.Message;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (NavFilesBtn.IsChecked != true) return;
        if (Keyboard.FocusedElement is TextBox) return;

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var sel = GetSelectedEntries();

        if (ctrl && e.Key == Key.A)
        {
            e.Handled = true;
            _selectedPaths.Clear();
            foreach (var r in _visibleFileRows) _selectedPaths.Add(r.Entry.VirtualPath);
            ApplyFilesFilter();
        }
        else if (ctrl && e.Key == Key.C && sel.Count > 0)
        {
            e.Handled = true;
            _fileClipboard = (false, sel);
            UpdateCommandBarAndStatus();
        }
        else if (ctrl && e.Key == Key.X && sel.Count > 0)
        {
            e.Handled = true;
            _fileClipboard = (true, sel);
            ApplyFilesFilter();
        }
        else if (ctrl && e.Key == Key.V && _fileClipboard is { Items.Count: > 0 })
        {
            e.Handled = true;
            ExecutePaste();
        }
        else if (e.Key == Key.F2 && sel.Count == 1)
        {
            e.Handled = true;
            StartRenameItem(sel[0]);
        }
        else if (e.Key == Key.Delete && sel.Count > 0)
        {
            e.Handled = true;
            DeleteEntries(sel);
        }
        else if (e.Key == Key.Enter && sel.Count == 1)
        {
            e.Handled = true;
            OpenFileEntry(sel[0]);
        }
        else if (e.Key == Key.Back && _currentRelPath != "/")
        {
            e.Handled = true;
            OnFilesUpClick(this, new RoutedEventArgs());
        }
        else if (e.Key == Key.Escape && _selectedPaths.Count > 0)
        {
            e.Handled = true;
            _selectedPaths.Clear();
            ApplyFilesFilter();
        }
    }

    // --- Shares ---
    private void OnToggleShareFormClick(object sender, RoutedEventArgs e)
    {
        SharesCreateCard.Visibility = SharesCreateCard.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnPickShareFileClick(object sender, RoutedEventArgs e)
    {
        var user = _lastUsers.FirstOrDefault(u => string.Equals(u.Username, ShareUserCombo.SelectedItem as string, StringComparison.OrdinalIgnoreCase));
        var initial = user is not null && Directory.Exists(user.HomeDir) ? user.HomeDir : _monitor.Config.StorageRoot;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите файл для общей ссылки",
            InitialDirectory = Directory.Exists(initial) ? initial : @"C:\"
        };
        if (dlg.ShowDialog(this) == true)
            ApplyPickedSharePhysicalPath(user, dlg.FileName);
    }

    private void OnPickShareFolderClick(object sender, RoutedEventArgs e)
    {
        var user = _lastUsers.FirstOrDefault(u => string.Equals(u.Username, ShareUserCombo.SelectedItem as string, StringComparison.OrdinalIgnoreCase));
        var initial = user is not null && Directory.Exists(user.HomeDir) ? user.HomeDir : _monitor.Config.StorageRoot;
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Выберите папку для общей ссылки",
            InitialDirectory = Directory.Exists(initial) ? initial : @"C:\"
        };
        if (dlg.ShowDialog(this) == true)
            ApplyPickedSharePhysicalPath(user, dlg.FolderName);
    }

    private void ApplyPickedSharePhysicalPath(ServerUserItem? user, string physicalPath)
    {
        var target = Path.GetFullPath(physicalPath);
        string? virt = null;
        if (user is not null)
        {
            foreach (var vf in user.VirtualFolders.OrderByDescending(v => v.MappedPath.Length))
            {
                var vfBase = Path.GetFullPath(vf.MappedPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(target, vfBase, StringComparison.OrdinalIgnoreCase))
                {
                    virt = vf.VirtualPath;
                    break;
                }
                if (target.StartsWith(vfBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    virt = $"{vf.VirtualPath.TrimEnd('/')}/{Path.GetRelativePath(vfBase, target).Replace('\\', '/')}";
                    break;
                }
            }
            if (virt is null && !string.IsNullOrWhiteSpace(user.HomeDir))
            {
                var homeBase = Path.GetFullPath(user.HomeDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (string.Equals(target, homeBase, StringComparison.OrdinalIgnoreCase))
                    virt = "/";
                else if (target.StartsWith(homeBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    virt = "/" + Path.GetRelativePath(homeBase, target).Replace('\\', '/');
            }
        }
        if (virt is null)
        {
            SharesFeedbackText.Text = "Выбранный объект находится вне домашней папки и разделов выбранного пользователя.";
            return;
        }
        SharePathBox.Text = virt;
        if (string.IsNullOrWhiteSpace(ShareNameBox.Text))
            ShareNameBox.Text = Path.GetFileName(target.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    }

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
        var maxTokens = int.TryParse(ShareMaxTokensBox.Text.Trim(), out var mt) && mt > 0 ? mt : 0;
        var password = string.IsNullOrEmpty(SharePasswordBox.Password) ? null : SharePasswordBox.Password;

        try
        {
            await _monitor.CreateShareAsync(uname, ShareNameBox.Text, SharePathBox.Text, hours, allowWrite, maxTokens, password);
            SharesFeedbackText.Text = "Общая ссылка создана.";
            ShareNameBox.Text = "";
            SharePasswordBox.Password = "";
            ShareMaxTokensBox.Text = "0";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            SharesFeedbackText.Text = $"Ошибка: {ex.Message}";
        }
    }

    private void OnCopyShareUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShareLinkItem item })
        {
            Clipboard.SetText(item.ShareUrl);
            SharesFeedbackText.Text = $"Ссылка «{item.Name}» скопирована.";
        }
    }

    private void OnOpenShareUrlClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ShareLinkItem item })
            Process.Start(new ProcessStartInfo { FileName = item.ShareUrl, UseShellExecute = true });
    }

    private async void OnRevokeShareClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ShareLinkItem item }) return;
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

    // --- Users ---
    private async void OnAddUserClick(object sender, RoutedEventArgs e)
    {
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var dlg = new UserEditorWindow(_monitor, null, ThemeService.ResolveIsDark(_prefs.Theme)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var snap = await _monitor.CollectAsync();
            SyncUserFolderRows(snap.Users, forceReset: true);
            await RefreshAsync();
        }
    }

    private async void OnEditUserClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ServerUserItem user }) return;
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var dlg = new UserEditorWindow(_monitor, user, ThemeService.ResolveIsDark(_prefs.Theme)) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            var snap = await _monitor.CollectAsync();
            SyncUserFolderRows(snap.Users, forceReset: true);
            await RefreshAsync();
        }
    }

    private async void OnToggleUserClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ServerUserItem user }) return;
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
        if (sender is not Button { Tag: ServerUserItem user }) return;
        UsersErrorBanner.Visibility = Visibility.Collapsed;
        var res = MessageBox.Show(
            this,
            $"Удалить учётную запись «{user.Username}»? Файлы на диске не удаляются.",
            "Подтверждение удаления",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            await _monitor.DeleteUserAsync(user.Username);
            var snap = await _monitor.CollectAsync();
            SyncUserFolderRows(snap.Users, forceReset: true);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            UsersErrorBanner.Visibility = Visibility.Visible;
            UsersErrorText.Text = ex.Message;
        }
    }

    // --- Updates & Settings ---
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
        UpdateThemeToggleGlyph();
        RenderBreadcrumbs();
        ApplyFilesFilter();
        foreach (var row in _userFolderRows) row.RefreshBrushes();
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
