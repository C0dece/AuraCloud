using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using AuraCloud.Models;
using AuraCloud.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Clipboard = System.Windows.Clipboard;

namespace AuraCloud;

public partial class QuickPassWindow : Window
{
    public sealed class QuickRowItem
    {
        public required ServiceMatchResult Match { get; init; }
        public string Title => Match.Service.Title;
        public string Subtitle => string.IsNullOrWhiteSpace(Match.Service.Username)
            ? (Match.Service.Urls.FirstOrDefault() ?? Match.Service.AppProcessNames.FirstOrDefault() ?? "Без логина")
            : Match.Service.Username;
        public Visibility MatchVisibility => Match.IsContextMatch ? Visibility.Visible : Visibility.Collapsed;
        public string ContainerBadge => Match.Container is not null ? $"[{Match.Container.Name}]" : "";
        public string TotpText { get; init; } = string.Empty;
        public Visibility TotpVisibility => string.IsNullOrEmpty(TotpText) ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class ContainerOption
    {
        public string? Id { get; init; }
        public string Label { get; init; } = string.Empty;
        public override string ToString() => Label;
    }

    private readonly VaultSyncService _vault;
    private readonly ActiveWindowContext _targetContext;
    private readonly Action<string>? _showToast;
    private bool _suppressDeactivate;
    private List<QuickRowItem> _items = new();

    public QuickPassWindow(VaultSyncService vault, ActiveWindowContext targetContext, Action<string>? showToast = null)
    {
        _vault = vault;
        _targetContext = targetContext;
        _showToast = showToast;

        InitializeComponent();

        TargetContextText.Text = !string.IsNullOrEmpty(targetContext.Domain)
            ? $"{targetContext.ProcessExe} • {targetContext.Domain}"
            : (!string.IsNullOrEmpty(targetContext.ProcessExe)
                ? $"{targetContext.ProcessExe}"
                : "Активное окно");

        Loaded += (_, _) =>
        {
            _vault.VaultChanged += OnExternalVaultChanged;
            RefreshViewState();
            _ = _vault.SyncNowAsync();
        };
        Closed += (_, _) => _vault.VaultChanged -= OnExternalVaultChanged;
    }

    private void OnExternalVaultChanged() => Dispatcher.Invoke(() =>
    {
        if (QuickCreatePanel.Visibility != Visibility.Visible)
            RefreshViewState();
    });

    private void RefreshViewState()
    {
        if (!_vault.IsUnlocked)
        {
            UnlockPanel.Visibility = Visibility.Visible;
            QuickCreatePanel.Visibility = Visibility.Collapsed;
            ResultsList.Visibility = Visibility.Collapsed;
            EmptyStateText.Visibility = Visibility.Collapsed;
            SearchBox.IsEnabled = false;
            AddHereBtn.IsEnabled = false;
            CopyBtn.IsEnabled = false;
            AutoTypeBtn.IsEnabled = false;
            UnlockPassBox.Focus();
            return;
        }

        UnlockPanel.Visibility = Visibility.Collapsed;
        QuickCreatePanel.Visibility = Visibility.Collapsed;
        ResultsList.Visibility = Visibility.Visible;
        SearchBox.IsEnabled = true;
        AddHereBtn.IsEnabled = true;
        RebuildResults();
        SearchBox.Focus();
    }

    private void RebuildResults()
    {
        var doc = _vault.GetDocumentSnapshot();
        var ranked = WindowContextService.RankServices(doc, _targetContext, SearchBox.Text);
        _items = ranked.Select(r =>
        {
            var totpSec = !string.IsNullOrWhiteSpace(r.Service.TotpSecretOverride)
                ? r.Service.TotpSecretOverride
                : r.Container?.TotpSecret;
            var totp = VaultCryptoService.GenerateTotp(totpSec);
            return new QuickRowItem
            {
                Match = r,
                TotpText = totp is { } t ? t.Code : string.Empty
            };
        }).ToList();

        ResultsList.ItemsSource = _items;
        EmptyStateText.Visibility = _items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_items.Count > 0)
            ResultsList.SelectedIndex = 0;

        UpdateButtonsEnabled();
    }

    private void UpdateButtonsEnabled()
    {
        var hasSel = ResultsList.SelectedItem is QuickRowItem;
        CopyBtn.IsEnabled = hasSel;
        AutoTypeBtn.IsEnabled = hasSel;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_vault.IsUnlocked) RebuildResults();
    }

    private void OnResultSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtonsEnabled();

    private void OnResultDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _ = AutoTypeSelectedAsync(passwordOnly: false);
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        if (!_vault.IsUnlocked)
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OnUnlockClick(this, new RoutedEventArgs());
            }
            return;
        }

        if (QuickCreatePanel.Visibility == Visibility.Visible) return;

        if (e.Key == Key.Down && _items.Count > 0)
        {
            e.Handled = true;
            ResultsList.SelectedIndex = Math.Min(_items.Count - 1, ResultsList.SelectedIndex + 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
        }
        else if (e.Key == Key.Up && _items.Count > 0)
        {
            e.Handled = true;
            ResultsList.SelectedIndex = Math.Max(0, ResultsList.SelectedIndex - 1);
            ResultsList.ScrollIntoView(ResultsList.SelectedItem);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            bool pwdOnly = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            _ = AutoTypeSelectedAsync(pwdOnly);
        }
        else if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (string.IsNullOrEmpty(SearchBox.SelectedText))
            {
                e.Handled = true;
                OnCopySelectedClick(this, new RoutedEventArgs());
            }
        }
        else if (e.Key == Key.T && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            if (ResultsList.SelectedItem is QuickRowItem row && !string.IsNullOrEmpty(row.TotpText))
            {
                e.Handled = true;
                Clipboard.SetText(row.TotpText);
                _showToast?.Invoke($"Код 2FA скопирован: {row.TotpText}");
                Close();
            }
        }
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        UnlockErrorText.Visibility = Visibility.Collapsed;
        UnlockBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _vault.UnlockOrInitializeAsync(UnlockPassBox.Password, rememberInDpapi: true);
            if (!ok)
            {
                UnlockErrorText.Text = msg;
                UnlockErrorText.Visibility = Visibility.Visible;
                return;
            }
            UnlockPassBox.Password = string.Empty;
            RefreshViewState();
        }
        finally
        {
            UnlockBtn.IsEnabled = true;
        }
    }

    private void OnAutoTypeSelectedClick(object sender, RoutedEventArgs e) =>
        _ = AutoTypeSelectedAsync(passwordOnly: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));

    private async Task AutoTypeSelectedAsync(bool passwordOnly)
    {
        if (ResultsList.SelectedItem is not QuickRowItem row) return;
        var svc = row.Match.Service;
        var pwd = row.Match.Container?.Password ?? string.Empty;
        var totpSec = !string.IsNullOrWhiteSpace(svc.TotpSecretOverride)
            ? svc.TotpSecretOverride
            : row.Match.Container?.TotpSecret;
        var totp = VaultCryptoService.GenerateTotp(totpSec)?.Code;

        var seq = passwordOnly
            ? "{PASSWORD}"
            : (!string.IsNullOrWhiteSpace(svc.AutoTypeSequence)
                ? svc.AutoTypeSequence
                : (string.IsNullOrWhiteSpace(svc.Username) ? "{PASSWORD}" : "{USERNAME}{TAB}{PASSWORD}"));

        _suppressDeactivate = true;
        Hide();
        await AutoTypeService.ExecuteAsync(_targetContext.Hwnd, seq, svc.Username, pwd, totp);

        _vault.UpdateVault(doc =>
        {
            var target = doc.Services.FirstOrDefault(s => s.Id == svc.Id);
            if (target is not null)
                target.LastUsedUtc = DateTime.UtcNow.ToString("O");
        });
        Close();
    }

    private void OnCopySelectedClick(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not QuickRowItem row) return;
        var pwd = row.Match.Container?.Password ?? string.Empty;
        if (string.IsNullOrEmpty(pwd)) return;
        Clipboard.SetText(pwd);
        ScheduleClipboardClear(pwd);
        _showToast?.Invoke($"Пароль для «{row.Title}» скопирован (очистка через 25 с).");
        Close();
    }

    public static void ScheduleClipboardClear(string copiedSecret)
    {
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(25));
            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
            {
                try
                {
                    if (Clipboard.ContainsText() && Clipboard.GetText() == copiedSecret)
                        Clipboard.Clear();
                }
                catch { }
            });
        });
    }

    private void OnStartQuickCreateClick(object sender, RoutedEventArgs e)
    {
        ResultsList.Visibility = Visibility.Collapsed;
        EmptyStateText.Visibility = Visibility.Collapsed;
        QuickCreatePanel.Visibility = Visibility.Visible;

        NewTitleBox.Text = !string.IsNullOrEmpty(_targetContext.Domain)
            ? _targetContext.Domain
            : (!string.IsNullOrEmpty(_targetContext.ProcessName) ? _targetContext.ProcessName : "Новый сервис");
        NewTargetBox.Text = !string.IsNullOrEmpty(_targetContext.BrowserUrl)
            ? _targetContext.BrowserUrl!
            : _targetContext.ProcessExe;
        NewPassBox.Text = PasswordGeneratorHelper.Generate();

        var doc = _vault.GetDocumentSnapshot();
        var options = new List<ContainerOption>
        {
            new() { Id = null, Label = "+ Создать новый контейнер пароля" }
        };
        foreach (var c in doc.Containers.Where(c => c.Kind != "note"))
        {
            options.Add(new ContainerOption { Id = c.Id, Label = $"Привязать к: {c.Name}" });
        }
        NewContainerCombo.ItemsSource = options;
        NewContainerCombo.SelectedIndex = 0;
        NewUserBox.Focus();
    }

    private void OnNewContainerChanged(object sender, SelectionChangedEventArgs e)
    {
        var isNew = (NewContainerCombo.SelectedItem as ContainerOption)?.Id is null;
        NewPassLabel.Visibility = isNew ? Visibility.Visible : Visibility.Collapsed;
        NewPassBox.IsEnabled = isNew;
    }

    private void OnRegenQuickPassClick(object sender, RoutedEventArgs e) =>
        NewPassBox.Text = PasswordGeneratorHelper.Generate();

    private void OnCancelQuickCreateClick(object sender, RoutedEventArgs e) => RefreshViewState();

    private async void OnSaveQuickCreateClick(object sender, RoutedEventArgs e)
    {
        var title = string.IsNullOrWhiteSpace(NewTitleBox.Text) ? "Сервис" : NewTitleBox.Text.Trim();
        var user = NewUserBox.Text.Trim();
        var target = NewTargetBox.Text.Trim();
        var selectedContainerId = (NewContainerCombo.SelectedItem as ContainerOption)?.Id;
        var ts = DateTime.UtcNow.ToString("O");
        string pwdToType;

        if (selectedContainerId is null)
        {
            selectedContainerId = Guid.NewGuid().ToString("N");
            pwdToType = NewPassBox.Text;
            var newContainer = new SecretContainer
            {
                Id = selectedContainerId,
                Name = title,
                Kind = "password",
                Password = pwdToType,
                PasswordUpdatedUtc = ts,
                CreatedUtc = ts,
                UpdatedUtc = ts
            };
            _vault.UpdateVault(doc =>
            {
                doc.Containers.Insert(0, newContainer);
                doc.Services.Insert(0, BuildNewService(selectedContainerId, title, user, target, ts));
            });
        }
        else
        {
            var doc = _vault.GetDocumentSnapshot();
            pwdToType = doc.Containers.FirstOrDefault(c => c.Id == selectedContainerId)?.Password ?? string.Empty;
            _vault.UpdateVault(d => d.Services.Insert(0, BuildNewService(selectedContainerId, title, user, target, ts)));
        }

        var seq = string.IsNullOrWhiteSpace(user) ? "{PASSWORD}" : "{USERNAME}{TAB}{PASSWORD}";
        _suppressDeactivate = true;
        Hide();
        await AutoTypeService.ExecuteAsync(_targetContext.Hwnd, seq, user, pwdToType);
        Close();
    }

    private static ServiceBinding BuildNewService(string containerId, string title, string user, string target, string ts)
    {
        var isUrl = target.Contains('.') && !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        return new ServiceBinding
        {
            Id = Guid.NewGuid().ToString("N"),
            ContainerId = containerId,
            Title = title,
            Kind = isUrl ? "web" : "desktop",
            Urls = isUrl ? new() { target } : new(),
            AppProcessNames = !isUrl && !string.IsNullOrEmpty(target) ? new() { target } : new(),
            Username = user,
            CreatedUtc = ts,
            UpdatedUtc = ts
        };
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (!_suppressDeactivate)
        {
            try { Close(); } catch { }
        }
    }
}
