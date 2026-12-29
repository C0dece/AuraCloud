using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using AuraCloud.Models;
using AuraCloud.Services;
using Clipboard = System.Windows.Clipboard;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace AuraCloud.Controls;

public partial class PasswordsPanel : System.Windows.Controls.UserControl
{
    private sealed class ListRowVm
    {
        public required string Id { get; init; }
        public required string Title { get; init; }
        public required string Subtitle { get; init; }
        public required string Badge { get; init; }
        public Visibility BadgeVisibility => string.IsNullOrEmpty(Badge) ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed class ContainerPickVm
    {
        public required string Id { get; init; }
        public required string Label { get; init; }
        public override string ToString() => Label;
    }

    private IVaultClient? _vault;
    private Action? _openQuickPicker;
    private readonly DispatcherTimer _totpTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private bool _containerMode;
    private bool _settingsOpen;
    private bool _isCompactWidth;
    private string? _selectedServiceId;
    private string? _selectedContainerId;
    private bool _suppressSelectionEvents;

    public PasswordsPanel()
    {
        InitializeComponent();
        _totpTimer.Tick += (_, _) => UpdateTotpDisplay();
        Unloaded += (_, _) => _totpTimer.Stop();
        Loaded += (_, _) =>
        {
            if (_vault?.IsUnlocked == true) _totpTimer.Start();
            ApplyResponsiveLayout();
        };
    }

    public void Initialize(IVaultClient vault, Action? openQuickPicker)
    {
        _vault = vault;
        _openQuickPicker = openQuickPicker;
        QuickPickerBtn.Visibility = openQuickPicker is null ? Visibility.Collapsed : Visibility.Visible;
        _vault.VaultChanged += () => Dispatcher.Invoke(RefreshState);
        RefreshState();
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        var nextCompact = e.NewSize.Width > 0 && e.NewSize.Width < 740;
        if (nextCompact != _isCompactWidth)
        {
            _isCompactWidth = nextCompact;
            ApplyResponsiveLayout();
        }
    }

    private void ApplyResponsiveLayout()
    {
        bool hasSelection = (!_containerMode && _selectedServiceId is not null) || (_containerMode && _selectedContainerId is not null);

        if (_isCompactWidth)
        {
            BackFromSvcBtn.Visibility = Visibility.Visible;
            BackFromContBtn.Visibility = Visibility.Visible;
            GapColDef.Width = new GridLength(0);

            if (hasSelection)
            {
                ListColDef.Width = new GridLength(0);
                DetailColDef.Width = new GridLength(1, GridUnitType.Star);
                ListPaneCard.Visibility = Visibility.Collapsed;
                DetailPaneCard.Visibility = Visibility.Visible;
            }
            else
            {
                ListColDef.Width = new GridLength(1, GridUnitType.Star);
                DetailColDef.Width = new GridLength(0);
                ListPaneCard.Visibility = Visibility.Visible;
                DetailPaneCard.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            BackFromSvcBtn.Visibility = Visibility.Collapsed;
            BackFromContBtn.Visibility = Visibility.Collapsed;
            ListColDef.Width = new GridLength(1, GridUnitType.Star);
            GapColDef.Width = new GridLength(12);
            DetailColDef.Width = new GridLength(360);
            ListPaneCard.Visibility = Visibility.Visible;
            DetailPaneCard.Visibility = Visibility.Visible;
        }
    }

    public void RefreshState()
    {
        if (_vault is null) return;

        if (!_vault.IsUnlocked)
        {
            _totpTimer.Stop();
            _settingsOpen = false;
            VaultSettingsCard.Visibility = Visibility.Collapsed;
            UnlockCard.Visibility = Visibility.Visible;
            UnlockedPanel.Visibility = Visibility.Collapsed;
            SettingsBtn.Visibility = Visibility.Collapsed;
            UnlockTitleText.Text = _vault.HasLocalCache ? "Открыть сейф" : "Создать сейф паролей";
            VaultStatusText.Text = _vault.HasLocalCache
                ? "Сейф заблокирован • локальный кэш готов"
                : "Задайте мастер-пароль один раз";
            return;
        }

        _totpTimer.Start();
        UnlockCard.Visibility = Visibility.Collapsed;
        UnlockedPanel.Visibility = _settingsOpen ? Visibility.Collapsed : Visibility.Visible;
        VaultSettingsCard.Visibility = _settingsOpen ? Visibility.Visible : Visibility.Collapsed;
        SettingsBtn.Visibility = Visibility.Visible;

        var revText = _vault.Revision > 0 ? $"#{_vault.Revision}" : "локальный";
        var dirtyText = _vault.IsDirty ? " • ожидание сети" : "";
        VaultStatusText.Text = $"Разблокировано • {revText}{dirtyText}";

        RebuildList();
        RefreshInspector();
        ApplyResponsiveLayout();
    }

    private void RebuildList()
    {
        if (_vault is null || !_vault.IsUnlocked) return;
        var doc = _vault.GetDocumentSnapshot();
        var q = SearchBox.Text.Trim();

        _suppressSelectionEvents = true;
        try
        {
            if (!_containerMode)
            {
                var cMap = doc.Containers.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
                var usage = doc.Services.GroupBy(s => s.ContainerId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                var rows = doc.Services
                    .Where(s => string.IsNullOrEmpty(q)
                        || s.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || s.Username.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || s.Urls.Any(u => u.Contains(q, StringComparison.OrdinalIgnoreCase))
                        || s.AppProcessNames.Any(p => p.Contains(q, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(s => s.Favorite)
                    .ThenBy(s => s.Title, StringComparer.CurrentCultureIgnoreCase)
                    .Select(s =>
                    {
                        cMap.TryGetValue(s.ContainerId, out var c);
                        var count = usage.GetValueOrDefault(s.ContainerId, 1);
                        return new ListRowVm
                        {
                            Id = s.Id,
                            Title = s.Title,
                            Subtitle = string.IsNullOrWhiteSpace(s.Username)
                                ? (s.Urls.FirstOrDefault() ?? s.AppProcessNames.FirstOrDefault() ?? "Без логина")
                                : s.Username,
                            Badge = count > 1 ? $"Общий · {count}" : string.Empty
                        };
                    })
                    .ToList();

                ItemsList.ItemsSource = rows;
                ListEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ItemsList.SelectedItem = rows.FirstOrDefault(r => r.Id == _selectedServiceId);
            }
            else
            {
                var usage = doc.Services.GroupBy(s => s.ContainerId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

                var rows = doc.Containers
                    .Where(c => c.Kind != "note")
                    .Where(c => string.IsNullOrEmpty(q)
                        || c.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || c.Notes.Contains(q, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(c => usage.TryGetValue(c.Id, out var l) ? l.Count : 0)
                    .ThenBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
                    .Select(c =>
                    {
                        var linked = usage.GetValueOrDefault(c.Id) ?? new List<ServiceBinding>();
                        return new ListRowVm
                        {
                            Id = c.Id,
                            Title = c.Name,
                            Subtitle = linked.Count > 0
                                ? string.Join(", ", linked.Take(3).Select(x => x.Title))
                                : "Нет привязанных сервисов",
                            Badge = $"{linked.Count} серв."
                        };
                    })
                    .ToList();

                ItemsList.ItemsSource = rows;
                ListEmptyText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ItemsList.SelectedItem = rows.FirstOrDefault(r => r.Id == _selectedContainerId);
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private void RefreshInspector()
    {
        if (_vault is null || !_vault.IsUnlocked) return;
        var doc = _vault.GetDocumentSnapshot();

        if (!_containerMode && _selectedServiceId is not null)
        {
            var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
            if (svc is not null)
            {
                InspectorPlaceholder.Visibility = Visibility.Collapsed;
                ContainerEditorPanel.Visibility = Visibility.Collapsed;
                ServiceEditorPanel.Visibility = Visibility.Visible;

                SvcTitleBox.Text = svc.Title;
                SvcUserBox.Text = svc.Username;
                SvcUrlsBox.Text = string.Join(", ", svc.Urls);
                SvcAppsBox.Text = string.Join(", ", svc.AppProcessNames);

                _suppressSelectionEvents = true;
                try
                {
                    var picks = doc.Containers
                        .Where(c => c.Kind != "note")
                        .Select(c => new ContainerPickVm
                        {
                            Id = c.Id,
                            Label = $"{c.Name} ({doc.Services.Count(s => s.ContainerId == c.Id)} серв.)"
                        })
                        .ToList();
                    SvcContainerCombo.ItemsSource = picks;
                    SvcContainerCombo.SelectedItem = picks.FirstOrDefault(p => p.Id == svc.ContainerId);
                }
                finally
                {
                    _suppressSelectionEvents = false;
                }

                var cont = doc.Containers.FirstOrDefault(c => c.Id == svc.ContainerId);
                SvcPwdBox.Text = cont?.Password ?? string.Empty;

                var siblingsCount = doc.Services.Count(s => s.ContainerId == svc.ContainerId && s.Id != svc.Id);
                if (siblingsCount > 0)
                {
                    SvcSharedWarnText.Text = $"Этот пароль разделяют ещё {siblingsCount} серв. — изменение обновит пароль везде.";
                    SvcSharedWarnText.Visibility = Visibility.Visible;
                    SvcSplitBtn.Visibility = Visibility.Visible;
                }
                else
                {
                    SvcSharedWarnText.Visibility = Visibility.Collapsed;
                    SvcSplitBtn.Visibility = Visibility.Collapsed;
                }

                UpdateTotpDisplay();
                return;
            }
        }

        if (_containerMode && _selectedContainerId is not null)
        {
            var cont = doc.Containers.FirstOrDefault(c => c.Id == _selectedContainerId);
            if (cont is not null)
            {
                InspectorPlaceholder.Visibility = Visibility.Collapsed;
                ServiceEditorPanel.Visibility = Visibility.Collapsed;
                ContainerEditorPanel.Visibility = Visibility.Visible;

                ContNameBox.Text = cont.Name;
                ContPwdBox.Text = cont.Password;
                ContTotpBox.Text = cont.TotpSecret;
                ContNotesBox.Text = cont.Notes;

                var linked = doc.Services.Where(s => s.ContainerId == cont.Id).ToList();
                ContLinkedText.Text = linked.Count == 0
                    ? "Нет привязанных сервисов"
                    : string.Join(", ", linked.Select(s => string.IsNullOrWhiteSpace(s.Username) ? s.Title : $"{s.Title} ({s.Username})"));
                return;
            }
        }

        InspectorPlaceholder.Visibility = Visibility.Visible;
        ServiceEditorPanel.Visibility = Visibility.Collapsed;
        ContainerEditorPanel.Visibility = Visibility.Collapsed;
    }

    private void UpdateTotpDisplay()
    {
        if (_vault is null || !_vault.IsUnlocked || _containerMode || _selectedServiceId is null)
        {
            SvcTotpRow.Visibility = Visibility.Collapsed;
            return;
        }
        var doc = _vault.GetDocumentSnapshot();
        var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
        var cont = svc is not null ? doc.Containers.FirstOrDefault(c => c.Id == svc.ContainerId) : null;
        var sec = !string.IsNullOrWhiteSpace(svc?.TotpSecretOverride) ? svc!.TotpSecretOverride : cont?.TotpSecret;
        var totp = VaultCryptoService.GenerateTotp(sec);
        if (totp is { } t)
        {
            SvcTotpText.Text = $"{t.Code[..3]} {t.Code[3..]} ({t.RemainingSec}с)";
            SvcTotpRow.Visibility = Visibility.Visible;
        }
        else
        {
            SvcTotpRow.Visibility = Visibility.Collapsed;
        }
    }

    private void OnUnlockBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) OnUnlockClick(sender, new RoutedEventArgs());
    }

    private async void OnUnlockClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null) return;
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
        }
        finally
        {
            UnlockBtn.IsEnabled = true;
        }
    }

    private void OnToggleSettingsClick(object sender, RoutedEventArgs e)
    {
        _settingsOpen = !_settingsOpen;
        ChangeMasterStatusText.Visibility = Visibility.Collapsed;
        RefreshState();
    }

    private async void OnChangeMasterClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null) return;
        ChangeMasterStatusText.Visibility = Visibility.Collapsed;

        if (NewMasterBox.Password != ConfirmMasterBox.Password)
        {
            ChangeMasterStatusText.Text = "Новые мастер-пароли не совпадают.";
            ChangeMasterStatusText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
            ChangeMasterStatusText.Visibility = Visibility.Visible;
            return;
        }

        ChangeMasterBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _vault.ChangeMasterPassphraseAsync(CurMasterBox.Password, NewMasterBox.Password);
            ChangeMasterStatusText.Text = msg;
            ChangeMasterStatusText.SetResourceReference(TextBlock.ForegroundProperty, ok ? "SuccessBrush" : "DangerBrush");
            ChangeMasterStatusText.Visibility = Visibility.Visible;
            if (ok)
            {
                CurMasterBox.Password = string.Empty;
                NewMasterBox.Password = string.Empty;
                ConfirmMasterBox.Password = string.Empty;
            }
        }
        finally
        {
            ChangeMasterBtn.IsEnabled = true;
        }
    }

    private void OnOpenQuickPickerClick(object sender, RoutedEventArgs e) => _openQuickPicker?.Invoke();

    private async void OnSyncVaultClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null) return;
        SyncVaultBtn.IsEnabled = false;
        try
        {
            var (ok, msg) = await _vault.SyncNowAsync();
            VaultStatusText.Text = ok ? msg : $"Офлайн: {msg}";
        }
        finally
        {
            SyncVaultBtn.IsEnabled = true;
        }
    }

    private void OnLockVaultClick(object sender, RoutedEventArgs e) => _vault?.Lock(clearSavedPassphrase: true);

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => RebuildList();

    private void OnBackToListClick(object sender, RoutedEventArgs e)
    {
        if (_containerMode) _selectedContainerId = null;
        else _selectedServiceId = null;
        RebuildList();
        RefreshInspector();
        ApplyResponsiveLayout();
    }

    private void OnModeServicesClick(object sender, RoutedEventArgs e)
    {
        _containerMode = false;
        ModeServicesBtn.Style = (Style)FindResource("PrimaryButtonStyle");
        ModeContainersBtn.Style = (Style)FindResource("SecondaryButtonStyle");
        RebuildList();
        RefreshInspector();
        ApplyResponsiveLayout();
    }

    private void OnModeContainersClick(object sender, RoutedEventArgs e)
    {
        _containerMode = true;
        ModeContainersBtn.Style = (Style)FindResource("PrimaryButtonStyle");
        ModeServicesBtn.Style = (Style)FindResource("SecondaryButtonStyle");
        RebuildList();
        RefreshInspector();
        ApplyResponsiveLayout();
    }

    private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents || ItemsList.SelectedItem is not ListRowVm row) return;
        if (_containerMode) _selectedContainerId = row.Id;
        else _selectedServiceId = row.Id;
        RefreshInspector();
        ApplyResponsiveLayout();
    }

    private void OnAddMainClick(object sender, RoutedEventArgs e)
    {
        if (_containerMode) OnAddContainerClick(sender, e);
        else OnAddServiceClick(sender, e);
    }

    private void OnAddServiceClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        var cId = Guid.NewGuid().ToString("N");
        var sId = Guid.NewGuid().ToString("N");
        _vault.UpdateVault(doc =>
        {
            doc.Containers.Insert(0, new SecretContainer
            {
                Id = cId,
                Name = "Новый сервис",
                Kind = "password",
                Password = PasswordGeneratorHelper.Generate(),
                PasswordUpdatedUtc = ts,
                CreatedUtc = ts,
                UpdatedUtc = ts
            });
            doc.Services.Insert(0, new ServiceBinding
            {
                Id = sId,
                ContainerId = cId,
                Title = "Новый сервис",
                Kind = "both",
                CreatedUtc = ts,
                UpdatedUtc = ts
            });
        });
        _containerMode = false;
        _selectedServiceId = sId;
        OnModeServicesClick(sender, e);
    }

    private void OnAddContainerClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        var cId = Guid.NewGuid().ToString("N");
        _vault.UpdateVault(doc =>
        {
            doc.Containers.Insert(0, new SecretContainer
            {
                Id = cId,
                Name = "Новая общая связка",
                Kind = "password",
                Password = PasswordGeneratorHelper.Generate(),
                PasswordUpdatedUtc = ts,
                CreatedUtc = ts,
                UpdatedUtc = ts
            });
        });
        _containerMode = true;
        _selectedContainerId = cId;
        OnModeContainersClick(sender, e);
    }

    private void OnAddServiceToContainerClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedContainerId is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        var sId = Guid.NewGuid().ToString("N");
        var cId = _selectedContainerId;
        _vault.UpdateVault(doc =>
        {
            doc.Services.Insert(0, new ServiceBinding
            {
                Id = sId,
                ContainerId = cId,
                Title = "Новый сервис",
                Kind = "both",
                CreatedUtc = ts,
                UpdatedUtc = ts
            });
        });
        _selectedServiceId = sId;
        OnModeServicesClick(sender, e);
    }

    private void OnSvcContainerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents || _vault is null || _selectedServiceId is null) return;
        if (SvcContainerCombo.SelectedItem is not ContainerPickVm pick) return;
        _vault.UpdateVault(doc =>
        {
            var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
            if (svc is not null)
            {
                svc.ContainerId = pick.Id;
                svc.UpdatedUtc = DateTime.UtcNow.ToString("O");
            }
        });
    }

    private void OnSaveServiceClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedServiceId is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        _vault.UpdateVault(doc =>
        {
            var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
            if (svc is null) return;
            svc.Title = string.IsNullOrWhiteSpace(SvcTitleBox.Text) ? "Сервис" : SvcTitleBox.Text.Trim();
            svc.Username = SvcUserBox.Text.Trim();
            svc.Urls = SvcUrlsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            svc.AppProcessNames = SvcAppsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
            svc.UpdatedUtc = ts;

            var cont = doc.Containers.FirstOrDefault(c => c.Id == svc.ContainerId);
            if (cont is not null && cont.Password != SvcPwdBox.Text)
            {
                if (!string.IsNullOrEmpty(cont.Password))
                {
                    cont.History.Insert(0, new SecretHistoryEntry { Password = cont.Password, ChangedUtc = ts });
                    if (cont.History.Count > 20) cont.History.RemoveRange(20, cont.History.Count - 20);
                }
                cont.Password = SvcPwdBox.Text;
                cont.PasswordUpdatedUtc = ts;
                cont.UpdatedUtc = ts;
            }
        });
    }

    private void OnDeleteServiceClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedServiceId is null) return;
        var id = _selectedServiceId;
        var ts = DateTime.UtcNow.ToString("O");
        _vault.UpdateVault(doc =>
        {
            doc.Services.RemoveAll(s => s.Id == id);
            doc.DeletedIds[id] = ts;
        });
        _selectedServiceId = null;
        RefreshState();
    }

    private void OnSplitSvcContainerClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedServiceId is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        _vault.UpdateVault(doc =>
        {
            var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
            if (svc is null) return;
            var src = doc.Containers.FirstOrDefault(c => c.Id == svc.ContainerId);
            var newId = Guid.NewGuid().ToString("N");
            doc.Containers.Insert(0, new SecretContainer
            {
                Id = newId,
                Name = svc.Title,
                Kind = src?.Kind ?? "password",
                Password = src?.Password ?? string.Empty,
                TotpSecret = src?.TotpSecret ?? string.Empty,
                PasswordUpdatedUtc = ts,
                CreatedUtc = ts,
                UpdatedUtc = ts
            });
            svc.ContainerId = newId;
            svc.UpdatedUtc = ts;
        });
    }

    private void OnSaveContainerClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedContainerId is null) return;
        var ts = DateTime.UtcNow.ToString("O");
        _vault.UpdateVault(doc =>
        {
            var cont = doc.Containers.FirstOrDefault(c => c.Id == _selectedContainerId);
            if (cont is null) return;
            cont.Name = string.IsNullOrWhiteSpace(ContNameBox.Text) ? "Связка" : ContNameBox.Text.Trim();
            if (cont.Password != ContPwdBox.Text)
            {
                if (!string.IsNullOrEmpty(cont.Password))
                {
                    cont.History.Insert(0, new SecretHistoryEntry { Password = cont.Password, ChangedUtc = ts });
                    if (cont.History.Count > 20) cont.History.RemoveRange(20, cont.History.Count - 20);
                }
                cont.Password = ContPwdBox.Text;
                cont.PasswordUpdatedUtc = ts;
            }
            cont.TotpSecret = ContTotpBox.Text.Trim();
            cont.Notes = ContNotesBox.Text;
            cont.UpdatedUtc = ts;
        });
    }

    private void OnDeleteContainerClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedContainerId is null) return;
        var id = _selectedContainerId;
        var docSnap = _vault.GetDocumentSnapshot();
        if (docSnap.Services.Any(s => s.ContainerId == id))
        {
            System.Windows.MessageBox.Show("Сначала отвяжите или удалите сервисы из этой связки.",
                "AuraCloud", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        _vault.UpdateVault(doc =>
        {
            doc.Containers.RemoveAll(c => c.Id == id);
            doc.DeletedIds[id] = DateTime.UtcNow.ToString("O");
        });
        _selectedContainerId = null;
        RefreshState();
    }

    private void OnGenSvcPwdClick(object sender, RoutedEventArgs e) => SvcPwdBox.Text = PasswordGeneratorHelper.Generate();
    private void OnGenContPwdClick(object sender, RoutedEventArgs e) => ContPwdBox.Text = PasswordGeneratorHelper.Generate();

    private void OnCopySvcUserClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SvcUserBox.Text)) Clipboard.SetText(SvcUserBox.Text);
    }

    private void OnCopySvcPwdClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(SvcPwdBox.Text))
        {
            Clipboard.SetText(SvcPwdBox.Text);
            ScheduleClipboardClear(SvcPwdBox.Text);
        }
    }

    private void OnCopyContPwdClick(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ContPwdBox.Text))
        {
            Clipboard.SetText(ContPwdBox.Text);
            ScheduleClipboardClear(ContPwdBox.Text);
        }
    }

    private void OnCopySvcTotpClick(object sender, RoutedEventArgs e)
    {
        if (_vault is null || _selectedServiceId is null) return;
        var doc = _vault.GetDocumentSnapshot();
        var svc = doc.Services.FirstOrDefault(s => s.Id == _selectedServiceId);
        var cont = svc is not null ? doc.Containers.FirstOrDefault(c => c.Id == svc.ContainerId) : null;
        var sec = !string.IsNullOrWhiteSpace(svc?.TotpSecretOverride) ? svc!.TotpSecretOverride : cont?.TotpSecret;
        var totp = VaultCryptoService.GenerateTotp(sec);
        if (totp is { } t) Clipboard.SetText(t.Code);
    }

    private static void ScheduleClipboardClear(string copiedSecret)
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
}
