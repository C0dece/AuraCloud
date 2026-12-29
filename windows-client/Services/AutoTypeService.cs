using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace AuraCloud.Services;

/// <summary>
/// Sends layout-independent Unicode keystrokes via Win32 SendInput to any foreground desktop application or browser.
/// </summary>
public static class AutoTypeService
{
    private const int INPUT_KEYBOARD = 1;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_BACK = 0x08;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_SHIFT = 0x10;

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public int type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL, wParamH;
    }

    public static async Task ExecuteAsync(
        IntPtr targetHwnd,
        string sequence,
        string username,
        string password,
        string? totpCode = null)
    {
        if (targetHwnd != IntPtr.Zero)
        {
            if (IsIconic(targetHwnd))
                ShowWindow(targetHwnd, 9); // SW_RESTORE
            SetForegroundWindow(targetHwnd);
        }

        // Wait briefly for target app to reclaim focus and release hotkey modifiers
        await Task.Delay(170);
        ReleaseModifiers();

        var tokens = Regex.Split(sequence, @"(\{[^}]+\})");
        foreach (var tok in tokens)
        {
            if (string.IsNullOrEmpty(tok)) continue;

            if (tok.StartsWith('{') && tok.EndsWith('}'))
            {
                var upper = tok[1..^1].Trim().ToUpperInvariant();
                if (upper == "USERNAME")
                {
                    TypeUnicodeString(username);
                }
                else if (upper == "PASSWORD")
                {
                    TypeUnicodeString(password);
                }
                else if (upper == "TOTP")
                {
                    if (!string.IsNullOrEmpty(totpCode))
                        TypeUnicodeString(totpCode);
                }
                else if (upper == "TAB")
                {
                    SendVirtualKey(VK_TAB);
                    await Task.Delay(35);
                }
                else if (upper == "ENTER" || upper == "RETURN")
                {
                    SendVirtualKey(VK_RETURN);
                    await Task.Delay(35);
                }
                else if (upper == "BACKSPACE")
                {
                    SendVirtualKey(VK_BACK);
                }
                else if (upper.StartsWith("DELAY ", StringComparison.Ordinal) &&
                         int.TryParse(upper["DELAY ".Length..].Trim(), out var ms))
                {
                    await Task.Delay(Math.Clamp(ms, 10, 5000));
                }
            }
            else
            {
                TypeUnicodeString(tok);
            }
        }
    }

    private static void ReleaseModifiers()
    {
        var inputs = new[]
        {
            MakeKeyInput(VK_CONTROL, 0, KEYEVENTF_KEYUP),
            MakeKeyInput(VK_MENU, 0, KEYEVENTF_KEYUP),
            MakeKeyInput(VK_SHIFT, 0, KEYEVENTF_KEYUP)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendVirtualKey(ushort vk)
    {
        var inputs = new[]
        {
            MakeKeyInput(vk, 0, 0),
            MakeKeyInput(vk, 0, KEYEVENTF_KEYUP)
        };
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void TypeUnicodeString(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        var list = new List<INPUT>(text.Length * 2);
        foreach (var ch in text)
        {
            list.Add(MakeKeyInput(0, ch, KEYEVENTF_UNICODE));
            list.Add(MakeKeyInput(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }

        // Send in chunks so target message queues do not drop large inputs
        const int batch = 64;
        for (int i = 0; i < list.Count; i += batch)
        {
            var slice = list.GetRange(i, Math.Min(batch, list.Count - i)).ToArray();
            SendInput((uint)slice.Length, slice, Marshal.SizeOf<INPUT>());
            if (i + batch < list.Count) Thread.Sleep(10);
        }
    }

    private static INPUT MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                wScan = scan,
                dwFlags = flags
            }
        }
    };
}
