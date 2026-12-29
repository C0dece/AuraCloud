using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace AuraCloud.Services;

/// <summary>
/// Registers a system-wide Windows hotkey (e.g. Ctrl+Alt+P) via a hidden NativeWindow message loop.
/// </summary>
public sealed class GlobalHotkeyService : WinForms.NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    private const int HotkeyId = 0xA02A;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private bool _registered;

    public event Action? HotkeyPressed;
    public string ActiveGesture { get; private set; } = string.Empty;

    public GlobalHotkeyService()
    {
        CreateHandle(new WinForms.CreateParams());
    }

    public bool TryRegister(string gesture)
    {
        Unregister();
        if (!TryParseGesture(gesture, out var mods, out var vk))
            return false;

        if (RegisterHotKey(Handle, HotkeyId, mods | MOD_NOREPEAT, vk))
        {
            _registered = true;
            ActiveGesture = gesture;
            return true;
        }
        return false;
    }

    public void Unregister()
    {
        if (_registered && Handle != IntPtr.Zero)
        {
            UnregisterHotKey(Handle, HotkeyId);
            _registered = false;
        }
    }

    protected override void WndProc(ref WinForms.Message m)
    {
        if (m.Msg == WM_HOTKEY && m.WParam.ToInt32() == HotkeyId)
        {
            HotkeyPressed?.Invoke();
        }
        base.WndProc(ref m);
    }

    private static bool TryParseGesture(string gesture, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;
        if (string.IsNullOrWhiteSpace(gesture)) return false;

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in parts)
        {
            if (part.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                part.Equals("Control", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_CONTROL;
            else if (part.Equals("Alt", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_ALT;
            else if (part.Equals("Shift", StringComparison.OrdinalIgnoreCase))
                modifiers |= MOD_SHIFT;
            else if (Enum.TryParse<WinForms.Keys>(part, true, out var key))
                vk = (uint)key;
        }

        return vk != 0 && modifiers != 0;
    }

    public void Dispose()
    {
        Unregister();
        DestroyHandle();
    }
}
