using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using AuraCloud.Models;
using Microsoft.Win32;

namespace AuraCloud.Services;

public static class ThemeService
{
    private const int DwmwaUseImmersiveDarkMode = 20;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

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
    }

    public static void ApplyWindowTitleBar(Window window, bool isDark)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = isDark ? 1 : 0;
        _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
    }
}
