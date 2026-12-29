using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AuraCloud.Models;
using Microsoft.Win32;

namespace AuraCloud.Services;

public static class ThemeService
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    public static bool IsSystemLight()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            var val = key?.GetValue("AppsUseLightTheme");
            return val is int i && i == 1;
        }
        catch
        {
            return false;
        }
    }

    public static bool ResolveIsDark(ThemePreference pref) => pref switch
    {
        ThemePreference.Dark => true,
        ThemePreference.Light => false,
        ThemePreference.System => !IsSystemLight(),
        _ => true
    };

    public static void Apply(ThemePreference pref, Window? window = null)
    {
        var isDark = ResolveIsDark(pref);
        var dictUri = new Uri(isDark ? "Themes/DarkColors.xaml" : "Themes/LightColors.xaml", UriKind.Relative);
        var appResources = System.Windows.Application.Current.Resources;

        // Replace only the active color dictionary (index 0)
        var newDict = new ResourceDictionary { Source = dictUri };
        if (appResources.MergedDictionaries.Count > 0)
            appResources.MergedDictionaries[0] = newDict;
        else
            appResources.MergedDictionaries.Add(newDict);

        if (window is not null)
        {
            ApplyWindowTitleBar(window, isDark);
        }

        foreach (Window w in System.Windows.Application.Current.Windows)
        {
            if (!ReferenceEquals(w, window))
            {
                ApplyWindowTitleBar(w, isDark);
            }
        }
    }

    public static void ApplyWindowTitleBar(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, ref dark, sizeof(int));

        // Windows 11 explicit caption & text color matching BgSidebarBrush / TextPrimaryBrush (COLORREF = 0x00BBGGRR)
        int captionColor = isDark ? 0x001B1614 : 0x00FDF3F2; // #14161B / #F2F3FD
        int textColor = isDark ? 0x00F8F5F3 : 0x00231C19;    // #F3F5F8 / #191C23
        _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColor, sizeof(int));
        _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColor, sizeof(int));

        _ = SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoZOrder | SwpFrameChanged);
    }
}
