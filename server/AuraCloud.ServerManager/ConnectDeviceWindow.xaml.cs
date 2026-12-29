using System.IO;
using System.Windows;
using System.Windows.Media;
using AuraCloud.ServerManager.Services;
using AuraCloud.Services;
using Net.Codecrete.QrCodeGenerator;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace AuraCloud.ServerManager;

public partial class ConnectDeviceWindow : Window
{
    private readonly string _username;
    private readonly string _connectUrl;
    private readonly string _profileJson;

    public ConnectDeviceWindow(ServerMonitorService monitor, string username)
    {
        InitializeComponent();
        var isDark = ThemeService.ResolveIsDark(ServerMonitorService.LoadUiPrefs().Theme);
        SourceInitialized += (_, _) => ThemeService.ApplyWindowTitleBar(this, isDark);
        _username = username;
        (_connectUrl, _profileJson) = monitor.BuildConnectProfileForUser(username);

        TitleText.Text = $"Подключение устройства: {username}";
        ConnectUrlBox.Text = _connectUrl;

        var webWan = string.IsNullOrWhiteSpace(monitor.Config.PublicWebUrl) ? monitor.Config.ListenUrl : monitor.Config.PublicWebUrl;
        var lanHost = monitor.ResolveLanHost();
        var listenPort = new Uri(monitor.Config.ListenUrl).Port;
        var webLan = string.IsNullOrWhiteSpace(lanHost) ? "не определён" : $"http://{lanHost}:{listenPort}";
        var sftpWan = $"{(string.IsNullOrWhiteSpace(monitor.Config.PublicSftpHost) ? new Uri(webWan).Host : monitor.Config.PublicSftpHost)}:{monitor.Config.PublicSftpPort}";
        var sftpLan = string.IsNullOrWhiteSpace(lanHost) ? "—" : $"{lanHost}:{monitor.Config.PublicSftpPort}";

        WebWanBox.Text = webWan;
        WebLanBox.Text = webLan;
        SftpBox.Text = $"{sftpWan}  |  LAN: {sftpLan}";
        WebDavBox.Text = string.IsNullOrWhiteSpace(monitor.Config.PublicWebDavUrl) ? webWan : monitor.Config.PublicWebDavUrl;

        QrImage.Source = RenderQrDrawing(_connectUrl);
    }

    public static DrawingImage RenderQrDrawing(string text)
    {
        var qr = QrCode.EncodeText(text, QrCode.Ecc.Medium);
        var size = qr.Size;
        var group = new GeometryGroup();
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                if (qr.GetModule(x, y))
                    group.Children.Add(new RectangleGeometry(new Rect(x, y, 1, 1)));
            }
        }

        var drawings = new DrawingGroup();
        drawings.Children.Add(new GeometryDrawing(System.Windows.Media.Brushes.White, null, new RectangleGeometry(new Rect(0, 0, size, size))));
        drawings.Children.Add(new GeometryDrawing(new SolidColorBrush(System.Windows.Media.Color.FromRgb(11, 16, 28)), null, group));
        var img = new DrawingImage(drawings);
        img.Freeze();
        return img;
    }

    private void OnCopyUrlClick(object sender, RoutedEventArgs e)
    {
        System.Windows.Clipboard.SetText(_connectUrl);
        FeedbackText.Text = "Ссылка auracloud:// скопирована в буфер обмена.";
    }

    private void OnSaveFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            FileName = $"auracloud-{_username}.auracloud",
            Filter = "Профиль AuraCloud (*.auracloud)|*.auracloud|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            File.WriteAllText(dlg.FileName, _profileJson);
            FeedbackText.Text = $"Файл профиля сохранён: {Path.GetFileName(dlg.FileName)}";
        }
    }
}
