using System.Diagnostics;
using System.Runtime.Versioning;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>
/// The HUD is the console's local web page shown in a chromeless Edge (or Chrome) app window with its own
/// profile, kept on top at the right edge of the primary screen. The console finds that window by its title and
/// treats it as its own: never a target, input there is not a takeover, masked out of the screen watcher.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HudWindow
{
    public const string TitleMarker = "Skydive VCF Console";

    private IntPtr _hwnd;
    private Process? _process;

    public IntPtr Handle => _hwnd != IntPtr.Zero && IsWindow(_hwnd) ? _hwnd : IntPtr.Zero;

    public static string? FindBrowser(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            var p = Environment.ExpandEnvironmentVariables(configured);
            return File.Exists(p) ? p : null;
        }
        var candidates = new[]
        {
            @"%ProgramFiles(x86)%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\Microsoft\Edge\Application\msedge.exe",
            @"%ProgramFiles%\Google\Chrome\Application\chrome.exe",
            @"%ProgramFiles(x86)%\Google\Chrome\Application\chrome.exe",
            @"%LOCALAPPDATA%\Google\Chrome\Application\chrome.exe",
        };
        return candidates.Select(Environment.ExpandEnvironmentVariables).FirstOrDefault(File.Exists);
    }

    /// <summary>Opens the HUD page in an app window and waits for it.</summary>
    public async Task<bool> OpenAsync(string browser, string url, int width, int height, bool topmost, CancellationToken ct)
    {
        int sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
        int w = Math.Clamp(width, 360, Math.Max(360, sw)), h = Math.Clamp(height, 480, Math.Max(480, sh - 40));
        int x = Math.Max(0, sw - w - 16), y = Math.Max(0, sh - h - 56);
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkydiveVCF", "hud-profile");
        Directory.CreateDirectory(profile);
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false };
        foreach (var a in new[]
                 {
                     "--app=" + url, "--user-data-dir=" + profile, $"--window-size={w},{h}", $"--window-position={x},{y}",
                     "--no-first-run", "--no-default-browser-check", "--disable-sync", "--disable-extensions",
                     "--disable-features=Translate,msEdgeSidebarV2,msUndersideButton,EdgeCollections",
                 })
            psi.ArgumentList.Add(a);
        _process = Process.Start(psi);
        var timer = Stopwatch.StartNew();
        while (timer.ElapsedMilliseconds < 20_000)
        {
            await Task.Delay(200, ct).ConfigureAwait(false);
            if (Find() is { } hwnd && hwnd != IntPtr.Zero)
            {
                _hwnd = hwnd;
                if (topmost) SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                return true;
            }
        }
        return false;
    }

    /// <summary>A visible top-level window whose title carries the HUD marker.</summary>
    public static IntPtr? Find()
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && WindowText(h).Contains(TitleMarker, StringComparison.Ordinal))
            {
                found = h;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found == IntPtr.Zero ? null : found;
    }

    /// <summary>True for the HUD window and anything inside it.</summary>
    public bool Owns(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var root = GetAncestor(hwnd, GA_ROOT);
        if (root == IntPtr.Zero) root = hwnd;
        if (Handle != IntPtr.Zero && root == _hwnd) return true;
        // Re-opened HUD windows (new handle) are recognised by title.
        return WindowText(root).Contains(TitleMarker, StringComparison.Ordinal);
    }

    public RECT? Rect() => Handle != IntPtr.Zero && GetWindowRect(_hwnd, out var r) ? r : null;

    public void BringToFront()
    {
        if (Handle == IntPtr.Zero) return;
        if (IsIconic(_hwnd)) ShowWindow(_hwnd, SW_RESTORE);
        SetForegroundWindow(_hwnd);
    }

    public void Close()
    {
        try { _process?.CloseMainWindow(); } catch (InvalidOperationException) { }
    }

    /// <summary>Closes every console window (HUD and settings), e.g. before the console restarts.</summary>
    public static void CloseAll()
    {
        var mine = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && WindowText(h).Contains(TitleMarker, StringComparison.Ordinal)) mine.Add(h);
            return true;
        }, IntPtr.Zero);
        foreach (var h in mine) PostMessage(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Another app window of the HUD's browser profile (the settings screen), centred on the primary screen.
    /// A window that carries <see cref="TitleMarker"/> is the console's own: never an agent target.</summary>
    public static bool OpenAux(string browser, string url, int width, int height)
    {
        int sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
        int w = Math.Min(width, sw - 40), h = Math.Min(height, sh - 80);
        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SkydiveVCF", "hud-profile");
        var psi = new ProcessStartInfo(browser) { UseShellExecute = false };
        foreach (var a in new[]
                 {
                     "--app=" + url, "--user-data-dir=" + profile, $"--window-size={w},{h}",
                     $"--window-position={Math.Max(0, (sw - w) / 2)},{Math.Max(0, (sh - h) / 2 - 20)}",
                     "--no-first-run", "--no-default-browser-check", "--disable-sync", "--disable-extensions",
                 })
            psi.ArgumentList.Add(a);
        try { using var _ = Process.Start(psi); return true; }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}
