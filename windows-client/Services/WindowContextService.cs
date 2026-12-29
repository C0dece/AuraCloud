using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using AuraCloud.Models;

namespace AuraCloud.Services;

public sealed record ActiveWindowContext(
    IntPtr Hwnd,
    string ProcessName,
    string ProcessExe,
    string WindowTitle,
    string? BrowserUrl,
    string? Domain);

public sealed class ServiceMatchResult
{
    public required ServiceBinding Service { get; init; }
    public SecretContainer? Container { get; init; }
    public int Score { get; init; }
    public bool IsContextMatch => Score > 0;
}

/// <summary>
/// Captures the foreground Windows application (HWND, .exe process, title, and browser URL when available)
/// and ranks matching password vault services.
/// </summary>
public static class WindowContextService
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "brave", "opera", "vivaldi", "browser", "firefox", "aurabrowser", "webview2_winui3_sample"
    };

    public static ActiveWindowContext CaptureForeground()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return new ActiveWindowContext(IntPtr.Zero, string.Empty, string.Empty, string.Empty, null, null);

        var titleSb = new StringBuilder(512);
        _ = GetWindowText(hwnd, titleSb, titleSb.Capacity);
        var title = titleSb.ToString().Trim();

        string procName = string.Empty;
        string procExe = string.Empty;
        try
        {
            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0)
            {
                using var proc = Process.GetProcessById((int)pid);
                procName = proc.ProcessName;
                procExe = proc.ProcessName + ".exe";
            }
        }
        catch { }

        string? url = null;
        string? domain = null;
        if (!string.IsNullOrEmpty(procName) && BrowserProcesses.Contains(procName))
        {
            url = TryReadBrowserUrlQuick(hwnd);
            domain = ExtractDomain(url);
        }

        return new ActiveWindowContext(hwnd, procName, procExe, title, url, domain);
    }

    private static string? TryReadBrowserUrlQuick(IntPtr hwnd)
    {
        try
        {
            var task = Task.Run(() =>
            {
                try
                {
                    var root = AutomationElement.FromHandle(hwnd);
                    if (root is null) return null;
                    var cond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
                    var edits = root.FindAll(TreeScope.Descendants, cond);
                    foreach (AutomationElement edit in edits)
                    {
                        if (edit.TryGetCurrentPattern(ValuePattern.Pattern, out var patObj) && patObj is ValuePattern vp)
                        {
                            var val = vp.Current.Value?.Trim();
                            if (!string.IsNullOrEmpty(val) &&
                                (val.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                                 || val.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                                 || (val.Contains('.') && !val.Contains(' '))))
                            {
                                return val;
                            }
                        }
                    }
                }
                catch { }
                return null;
            });

            return task.Wait(140) ? task.Result : null;
        }
        catch
        {
            return null;
        }
    }

    public static string? ExtractDomain(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        var norm = rawUrl.Contains("://", StringComparison.Ordinal) ? rawUrl.Trim() : $"https://{rawUrl.Trim()}";
        if (Uri.TryCreate(norm, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? uri.Host[4..]
                : uri.Host;
        }
        return null;
    }

    public static List<ServiceMatchResult> RankServices(
        VaultDocument doc,
        ActiveWindowContext ctx,
        string? query = null)
    {
        var containers = doc.Containers.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);
        var q = (query ?? string.Empty).Trim();
        var results = new List<ServiceMatchResult>();

        foreach (var svc in doc.Services)
        {
            containers.TryGetValue(svc.ContainerId, out var cont);

            if (!string.IsNullOrEmpty(q))
            {
                bool hit =
                    svc.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    svc.Username.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    svc.Urls.Any(u => u.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    svc.AppProcessNames.Any(p => p.Contains(q, StringComparison.OrdinalIgnoreCase)) ||
                    (cont?.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
                if (!hit) continue;
            }

            int score = ScoreService(svc, ctx);
            results.Add(new ServiceMatchResult
            {
                Service = svc,
                Container = cont,
                Score = score
            });
        }

        return results
            .OrderByDescending(r => r.Score)
            .ThenByDescending(r => r.Service.Favorite)
            .ThenBy(r => r.Service.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    private static int ScoreService(ServiceBinding svc, ActiveWindowContext ctx)
    {
        int score = 0;

        // 1. URL / Domain match (strongest when browser URL is detected)
        if (!string.IsNullOrWhiteSpace(ctx.Domain))
        {
            foreach (var rawUrl in svc.Urls)
            {
                var d = ExtractDomain(rawUrl);
                if (string.IsNullOrEmpty(d)) continue;
                if (string.Equals(d, ctx.Domain, StringComparison.OrdinalIgnoreCase))
                    score = Math.Max(score, 100);
                else if (ctx.Domain.EndsWith("." + d, StringComparison.OrdinalIgnoreCase) ||
                         d.EndsWith("." + ctx.Domain, StringComparison.OrdinalIgnoreCase))
                    score = Math.Max(score, 85);
            }
        }

        // 2. Desktop process (.exe) match
        if (!string.IsNullOrWhiteSpace(ctx.ProcessName))
        {
            foreach (var p in svc.AppProcessNames)
            {
                var clean = p.Trim().TrimEnd('*');
                if (string.Equals(clean, ctx.ProcessExe, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(clean, ctx.ProcessName, StringComparison.OrdinalIgnoreCase))
                {
                    score = Math.Max(score, 90);
                }
            }
        }

        // 3. Window title pattern or title match
        if (!string.IsNullOrWhiteSpace(ctx.WindowTitle))
        {
            foreach (var pat in svc.WindowTitlePatterns)
            {
                var clean = pat.Replace("*", "").Trim();
                if (!string.IsNullOrEmpty(clean) && ctx.WindowTitle.Contains(clean, StringComparison.OrdinalIgnoreCase))
                    score = Math.Max(score, 75);
            }

            if (!string.IsNullOrWhiteSpace(svc.Title) &&
                svc.Title.Length >= 3 &&
                ctx.WindowTitle.Contains(svc.Title, StringComparison.OrdinalIgnoreCase))
            {
                score = Math.Max(score, 55);
            }
        }

        return score;
    }
}
