using System.Windows;
using System.Windows.Controls;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;

namespace AuraCloud.ServerManager;

public partial class UserEditorWindow : Window
{
    private readonly ServerMonitorService _monitor;
    private readonly ServerUserItem? _existing;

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
        }
        else
        {
            PresetCombo.SelectedIndex = 0;
            HomeDirBox.Text = monitor.Config.StorageRoot;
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
                    DescBox.Text);
            }
            else
            {
                var nextName = UsernameBox.Text.Trim();
                await _monitor.UpdateUserAsync(
                    _existing.Username,
                    string.Equals(nextName, _existing.Username, StringComparison.Ordinal) ? null : nextName,
                    _existing.Status,
                    PasswordBox.Password,
                    HomeDirBox.Text,
                    quotaGb,
                    preset,
                    isAdmin,
                    DescBox.Text);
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
}
