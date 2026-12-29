using System.Windows;
using System.Windows.Controls;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;

namespace AuraCloud.ServerManager;

public partial class UserEditorWindow : Window
{
    private readonly ServerMonitorService _monitor;
    private readonly ServerUserItem? _existing;
    private readonly List<VfDraft> _virtualFolders = new();

    private sealed class VfDraft
    {
        public string VirtualPath { get; set; } = string.Empty;
        public string MappedPath { get; set; } = string.Empty;
    }

    public UserEditorWindow(ServerMonitorService monitor, ServerUserItem? existing, bool isDark)
    {
        InitializeComponent();
        _monitor = monitor;
        _existing = existing;

        SourceInitialized += (_, _) => ThemeService.ApplyWindowTitleBar(this, isDark);

        if (existing is not null)
        {
            Title = $"Редактирование: {existing.Username}";
            TitleText.Text = $"Редактирование: {existing.Username}";
            UsernameBox.Text = existing.Username;
            UsernameBox.IsEnabled = true;
            PasswordLabel.Text = "Новый пароль (оставьте пустым, чтобы не менять)";
            HomeDirBox.Text = existing.HomeDir;
            QuotaBox.Text = existing.QuotaGb.ToString();
            DescBox.Text = existing.Description ?? "";
            AdminToggle.IsChecked = existing.IsPortalAdmin;
            PresetCombo.SelectedIndex = existing.PermissionPreset switch
            {
                "readwrite" => 1,
                "readonly" => 2,
                _ => 0
            };
            StatusPanel.Visibility = Visibility.Visible;
            StatusCombo.SelectedIndex = existing.Status == 1 ? 0 : 1;
            foreach (var vf in existing.VirtualFolders)
                _virtualFolders.Add(new VfDraft { VirtualPath = vf.VirtualPath, MappedPath = vf.MappedPath });
        }
        else
        {
            PresetCombo.SelectedIndex = 0;
            HomeDirBox.Text = string.Empty;
        }

        BuildQuickDriveButtons();
        RenderVirtualFolders();
        if (existing is not null)
            _ = LoadVaultStatusAsync(existing.Username);
    }

    private async Task LoadVaultStatusAsync(string username)
    {
        try
        {
            var st = await _monitor.GetUserVaultStatusAsync(username);
            if (!st.HasVault)
            {
                VaultStatusText.Text = "Сейф паролей ещё не создан. Можно задать стартовый мастер-пароль.";
                ResetVaultBtn.Visibility = Visibility.Collapsed;
            }
            else if (st.HasRecoveryKey)
            {
                VaultStatusText.Text = $"Сейф активен (#{st.Revision}). Смена перешифрует пароли без потери данных.";
                ResetVaultBtn.Visibility = Visibility.Visible;
            }
            else
            {
                VaultStatusText.Text = $"Сейф #{st.Revision}: ключ восстановления не привязан (смена невозможна без сброса; он создастся при следующем входе пользователя).";
                VaultMasterPassBox.IsEnabled = false;
                ResetVaultBtn.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    private void BuildQuickDriveButtons()
    {
        QuickDriveButtonsPanel.Children.Clear();
        foreach (var (root, label, _, freeBytes) in ServerMonitorService.GetReadyDrives())
        {
            var shortDrive = root.TrimEnd('\\');
            var btn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Height = 26,
                Padding = new Thickness(8, 0, 8, 0),
                FontSize = 11.5,
                Content = $"+ {shortDrive}",
                ToolTip = $"Добавить {label} ({ServerMonitorService.FormatBytes(freeBytes)} своб.)",
                Margin = new Thickness(0, 0, 4, 0)
            };
            btn.Click += (_, _) =>
            {
                var letter = shortDrive.TrimEnd(':');
                var vpath = $"/Диск {letter}";
                var idx = 2;
                while (_virtualFolders.Any(v => string.Equals(v.VirtualPath, vpath, StringComparison.OrdinalIgnoreCase)))
                    vpath = $"/Диск {letter} ({idx++})";
                _virtualFolders.Add(new VfDraft { VirtualPath = vpath, MappedPath = root });
                RenderVirtualFolders();
            };
            QuickDriveButtonsPanel.Children.Add(btn);
        }

        var addEmptyBtn = new System.Windows.Controls.Button
        {
            Style = (Style)FindResource("SecondaryButtonStyle"),
            Height = 26,
            Padding = new Thickness(8, 0, 8, 0),
            FontSize = 11.5,
            Content = "+ Раздел"
        };
        addEmptyBtn.Click += (_, _) =>
        {
            var vpath = "/Раздел";
            var idx = 2;
            while (_virtualFolders.Any(v => string.Equals(v.VirtualPath, vpath, StringComparison.OrdinalIgnoreCase)))
                vpath = $"/Раздел {idx++}";
            _virtualFolders.Add(new VfDraft { VirtualPath = vpath, MappedPath = string.Empty });
            RenderVirtualFolders();
        };
        QuickDriveButtonsPanel.Children.Add(addEmptyBtn);
    }

    private void RenderVirtualFolders()
    {
        VirtualFoldersListPanel.Children.Clear();
        NoVfText.Visibility = _virtualFolders.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var item in _virtualFolders.ToList())
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var vpBox = new System.Windows.Controls.TextBox
            {
                Style = (Style)FindResource("InputBoxStyle"),
                FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                Text = item.VirtualPath,
                Tag = "/Диск G"
            };
            vpBox.TextChanged += (_, _) => item.VirtualPath = vpBox.Text;
            Grid.SetColumn(vpBox, 0);

            var mpBox = new System.Windows.Controls.TextBox
            {
                Style = (Style)FindResource("InputBoxStyle"),
                FontFamily = new System.Windows.Media.FontFamily("Cascadia Mono, Consolas"),
                FontSize = 12,
                Text = item.MappedPath,
                Tag = @"G:\"
            };
            mpBox.TextChanged += (_, _) => item.MappedPath = mpBox.Text;
            Grid.SetColumn(mpBox, 2);

            var browseBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("SecondaryButtonStyle"),
                Height = 32,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
                Content = "…"
            };
            browseBtn.Click += (_, _) =>
            {
                var dlg = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Выберите папку или диск раздела",
                    InitialDirectory = System.IO.Directory.Exists(item.MappedPath) ? item.MappedPath : _monitor.Config.StorageRoot
                };
                if (dlg.ShowDialog(this) == true)
                {
                    item.MappedPath = dlg.FolderName;
                    mpBox.Text = dlg.FolderName;
                }
            };
            Grid.SetColumn(browseBtn, 4);

            var removeBtn = new System.Windows.Controls.Button
            {
                Style = (Style)FindResource("DangerButtonStyle"),
                Height = 32,
                Padding = new Thickness(10, 0, 10, 0),
                FontSize = 12,
                Content = "✕"
            };
            removeBtn.Click += (_, _) =>
            {
                _virtualFolders.Remove(item);
                RenderVirtualFolders();
            };
            Grid.SetColumn(removeBtn, 6);

            grid.Children.Add(vpBox);
            grid.Children.Add(mpBox);
            grid.Children.Add(browseBtn);
            grid.Children.Add(removeBtn);
            VirtualFoldersListPanel.Children.Add(grid);
        }
    }

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;
        if (!long.TryParse(QuotaBox.Text.Trim(), out var quotaGb) || quotaGb < 0)
        {
            ErrorText.Text = "Квота должна быть неотрицательным числом (в ГБ).";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        var preset = (PresetCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? "full";
        var isAdmin = AdminToggle.IsChecked == true;
        var cleanVfs = _virtualFolders
            .Where(v => !string.IsNullOrWhiteSpace(v.VirtualPath) && !string.IsNullOrWhiteSpace(v.MappedPath))
            .Select(v => new VirtualFolderEntry(v.VirtualPath.Trim(), v.MappedPath.Trim()))
            .ToList();

        try
        {
            if (_existing is null)
            {
                await _monitor.CreateUserAsync(
                    UsernameBox.Text,
                    PasswordBox.Password,
                    HomeDirBox.Text,
                    quotaGb,
                    preset,
                    isAdmin,
                    DescBox.Text,
                    cleanVfs,
                    string.IsNullOrWhiteSpace(VaultMasterPassBox.Password) ? null : VaultMasterPassBox.Password);
            }
            else
            {
                var nextName = UsernameBox.Text.Trim();
                var nextStatus = StatusCombo.SelectedIndex == 1 ? 0 : 1;
                await _monitor.UpdateUserAsync(
                    _existing.Username,
                    string.Equals(nextName, _existing.Username, StringComparison.Ordinal) ? null : nextName,
                    nextStatus,
                    PasswordBox.Password,
                    HomeDirBox.Text,
                    quotaGb,
                    preset,
                    isAdmin,
                    DescBox.Text,
                    cleanVfs,
                    string.IsNullOrWhiteSpace(VaultMasterPassBox.Password) ? null : VaultMasterPassBox.Password);
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private async void OnResetVaultClick(object sender, RoutedEventArgs e)
    {
        if (_existing is null) return;
        var res = System.Windows.MessageBox.Show(
            $"Сбросить сейф паролей пользователя «{_existing.Username}»?\nВсе сохранённые пароли этого пользователя будут удалены безвозвратно.",
            "Сброс сейфа",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;

        try
        {
            await _monitor.ResetUserVaultAsync(_existing.Username);
            VaultMasterPassBox.IsEnabled = true;
            await LoadVaultStatusAsync(_existing.Username);
        }
        catch (Exception ex)
        {
            ErrorText.Text = ex.Message;
            ErrorText.Visibility = Visibility.Visible;
        }
    }

    private void OnBrowseHomeDirClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Выберите папку или диск для пользователя",
            InitialDirectory = string.IsNullOrWhiteSpace(HomeDirBox.Text) ? _monitor.Config.StorageRoot : HomeDirBox.Text
        };
        if (dlg.ShowDialog(this) == true)
            HomeDirBox.Text = dlg.FolderName;
    }
}
