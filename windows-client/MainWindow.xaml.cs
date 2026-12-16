using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AuraCloud.Models;
using AuraCloud.Services;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace AuraCloud;

public partial class MainWindow : Window
{
    private readonly SettingsAndSecrets _store;
    private readonly AuraCloudApiClient _apiClient;
    private readonly RcloneMountService _mountService;
    private readonly ClientUpdateService _updateService = new();
    private readonly Action _exitAction;

    private AppSettings _settings;
    private ClientUpdateInfo? _pendingUpdate;
    private bool _initializing = true;
    private bool _busy;

    public MainWindow(
        SettingsAndSecrets store,
        AuraCloudApiClient apiClient,
        RcloneMountService mountService,
        Action exitAction)
    {
        InitializeComponent();
        _store = store;
        _apiClient = apiClient;
        _mountService = mountService;
        _exitAction = exitAction;
        _settings = _store.LoadSettings();

        SourceInitialized += (_, _) =>
        {
            ThemeService.ApplyWindowTitleBar(this, ThemeService.ResolveIsDark(_settings.Theme));
        };

        _mountService.StateChanged += (_, msg) => Dispatcher.Invoke(() => UpdateStatusVisuals(msg));
        Closing += OnWindowClosing;

        LoadFormValues();
        RefreshEnvironmentBanner();
        RefreshDriveOptions();
        UpdateStatusVisuals(null);
        SidebarVersionText.Text = $"v{ClientUpdateService.CurrentVersion}";
        UpdateVersionText.Text = $"Текущая версия: v{ClientUpdateService.CurrentVersion}";
        UpdateRepoText.Text = $"Источник: {_settings.GithubRepo} (канал {_settings.UpdateChannel})";
        _initializing = false;
    }

    public void RefreshUiFromState()
    {
        RefreshEnvironmentBanner();
        RefreshDriveOptions();
        UpdateStatusVisuals(null);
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
        PanelConnect.Visibility = NavConnectBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = NavSettingsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PanelUpdates.Visibility = NavUpdatesBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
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
        VfsModeCombo.SelectedIndex = _settings.VfsCacheMode == "full" ? 1 : 0;

        ToggleProtocolInputs();
        UpdateEndpointSummary();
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
            StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
            SidebarDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SuccessBrush");
            StatusText.Text = $"Подключён ({drive})";
            StatusText.SetResourceReference(TextBlock.ForegroundProperty, "SuccessBrush");
            StatusBadge.SetResourceReference(Border.BackgroundProperty, "SuccessBgBrush");
            SidebarStatusText.Text = $"Диск {drive} активен";
            ConnectToggleBtn.Content = "Отключить диск";
            OpenDriveBtn.IsEnabled = true;
            DriveLetterCombo.IsEnabled = false;
            ErrorBanner.Visibility = Visibility.Collapsed;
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
        }
        finally
        {
            RefreshStatsBtn.IsEnabled = true;
        }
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

            SetConnectFeedback("Профиль импортирован. Введите пароль и нажмите «Проверить и сохранить».", isError: false);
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

        _settings.CloudApiUrl = PortalUrlBox.Text.Trim().TrimEnd('/');
        _settings.Protocol = ProtocolCombo.SelectedIndex == 1 ? MountProtocol.WebDav : MountProtocol.Sftp;
        _settings.SftpHost = SftpHostBox.Text.Trim();
        _settings.LanHost = LanHostBox.Text.Trim();
        _settings.SftpPort = port;
        _settings.WebDavUrl = WebDavUrlBox.Text.Trim().TrimEnd('/');
        _settings.Username = UsernameBox.Text.Trim();

        _store.SaveSettings(_settings);
        _store.SavePassword(PasswordBox.Password);
        UpdateEndpointSummary();

        SaveConnectBtn.IsEnabled = false;
        SetConnectFeedback("Проверка подключения к серверу...", isError: false);

        try
        {
            var effectiveUrl = await RcloneMountService.ResolveEffectiveApiUrlAsync(_settings);
            if (string.IsNullOrWhiteSpace(effectiveUrl))
            {
                SetConnectFeedback("Параметры сохранены локально (URL портала не указан).", isError: false);
                return;
            }

            var res = await _apiClient.CheckUserAsync(effectiveUrl, _settings.Username, PasswordBox.Password);
            if (res.Success)
            {
                SetConnectFeedback("Подключение подтверждено и сохранено в DPAPI.", isError: false);
                await RefreshStorageStatsAsync();
            }
            else
            {
                SetConnectFeedback($"Сохранено, но сервер ответил: {res.ErrorMessage}", isError: true);
            }
        }
        finally
        {
            SaveConnectBtn.IsEnabled = true;
        }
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
        _store.SaveSettings(_settings);
        SettingsAndSecrets.SetStartupEnabled(StartupToggle.IsChecked == true);
        UpdateEndpointSummary();
    }

    private void OnVfsModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializing) return;
        _settings.VfsCacheMode = VfsModeCombo.SelectedIndex == 1 ? "full" : "writes";
        _store.SaveSettings(_settings);
    }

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
