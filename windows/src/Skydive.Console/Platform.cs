using System.Runtime.Versioning;
using Skydive.Policy;
using Skydive.Windows;

namespace Skydive.Console;

/// <summary>What the console needs from the machine it runs on: the real Windows desktop, or the simulator.</summary>
public interface IPlatform : IDisposable
{
    IDesktop Desktop { get; }
    bool IsSimulator { get; }
    bool HooksInstalled { get; }
    bool ScreenWatchRunning { get; }
    IReadOnlyList<string> Warnings { get; }
    (string? App, string? Url) TargetInfo();
    void Wire(ConsoleHost host);
    string? ReadKey(string target);
    void WriteKey(string target, string key);
    void DeleteKey(string target);
    /// <summary>Opens a console URL in the dedicated VCF browser; null on success, else an error.</summary>
    string? OpenUrl(string url);
    Task<string?> OpenHudAsync(string url);
    /// <summary>Checks a second approver with their own Windows logon; null = not supported here.</summary>
    Task<ApproverResult>? VerifyApprover(string caption, string message, string group);
    /// <summary>Who may change the managed config file besides administrators (empty = safe).</summary>
    IReadOnlyList<string> ConfigWritableBy(string path);
    /// <summary>Screenshots for the trail (null: not available).</summary>
    IScreenCapture? CreateCapture(ConsoleConfig cfg);
    /// <summary>Opens a local file (the timeline report) with the default program.</summary>
    void OpenFile(string path);
    /// <summary>False once the HUD window has gone away (the console then exits).</summary>
    bool HudAlive { get; }
    /// <summary>Opens the settings screen in its own window; false = let the HUD page open it.</summary>
    bool OpenSettingsWindow(string url);
    /// <summary>Closes the console's windows (before a restart).</summary>
    void CloseWindows();
    /// <summary>Writes the managed config through an elevated run of this executable (UAC); null on success, else why not.</summary>
    Task<string?> ApplyConfigElevatedAsync(string payloadFile, string sha256, string target, string resultFile);
}

public sealed class SimPlatform : IPlatform
{
    private readonly SimulatedDesktop _sim = new();
    public IDesktop Desktop => _sim;
    public bool IsSimulator => true;
    public bool HooksInstalled => false;
    public bool ScreenWatchRunning => false;
    public IReadOnlyList<string> Warnings => Array.Empty<string>();
    public (string? App, string? Url) TargetInfo() => (_sim.FrontApp, _sim.FrontApp == "Browser" ? "sim://" + _sim.CurrentPath : null);
    public void Wire(ConsoleHost host) { }
    // Simulator / development only: the environment of the shell that started it.
    public string? ReadKey(string target) => Environment.GetEnvironmentVariable("SKYDIVE_LLM_API_KEY");
    public void WriteKey(string target, string key) => throw new InvalidOperationException("키 저장은 Windows 자격 증명 관리자에서만 지원됩니다");
    public void DeleteKey(string target) => throw new InvalidOperationException("키 저장은 Windows 자격 증명 관리자에서만 지원됩니다");
    public string? OpenUrl(string url) => null;
    public Task<string?> OpenHudAsync(string url) => Task.FromResult<string?>(null);
    public bool HudAlive => true;
    public IScreenCapture? CreateCapture(ConsoleConfig cfg) => new SimulatedCapture(_sim);
    public Task<ApproverResult>? VerifyApprover(string caption, string message, string group) => null;
    public IReadOnlyList<string> ConfigWritableBy(string path) => Array.Empty<string>();
    public void OpenFile(string path) { }
    public bool OpenSettingsWindow(string url) => false;
    public void CloseWindows() { }
    public Task<string?> ApplyConfigElevatedAsync(string payloadFile, string sha256, string target, string resultFile) =>
        Task.FromResult<string?>("관리자 권한 저장은 Windows에서만 지원됩니다");
    public void Dispose() { }
}

[SupportedOSPlatform("windows")]
public sealed class WindowsPlatform : IPlatform
{
    private readonly ConsoleConfig _cfg;
    private readonly HudWindow _hud = new();
    private readonly AgentCursor? _cursor;
    private readonly Win32Loop _loop;
    private readonly ScreenWatcher? _watcher;
    private readonly UiaDesktop _desktop;
    private readonly List<string> _warnings = new();
    private bool _hudOpened;

    public WindowsPlatform(ConsoleConfig cfg)
    {
        _cfg = cfg;
        _loop = new Win32Loop { IsOwnWindow = _hud.Owns, OwnRect = _hud.Rect, Pointer = cfg.Ui.PointerMode };
        _loop.Start(KeyChord.Parse(cfg.Ui.Hotkey));
        if (_loop.HotkeyError != null) _warnings.Add(_loop.HotkeyError);
        if (!_loop.HooksInstalled) _warnings.Add("입력 감시 후킹을 설치하지 못했습니다: 사용자가 클릭하거나 키를 눌러도 자동으로 멈추지 않습니다 (정지 버튼 사용)");
        if (cfg.Watch.ScreenWatch)
        {
            _watcher = new ScreenWatcher(cfg.Watch.Fps) { Exclude = _hud.Rect };
            _watcher.Start();
        }
        _desktop = new UiaDesktop(cfg, new InputInjector(), _loop, _watcher, _hud.Owns);
        if (cfg.Ui.PointerMode == PointerMode.Agent)
        {
            _cursor = new AgentCursor();
            _cursor.Start();
            if (_cursor.Available)
            {
                _desktop.OnPointer = _cursor.Show;
                _desktop.HideOverlays = _cursor.HideNow;
                if (_watcher != null) _watcher.ExcludeAlso = _cursor.Rect;
            }
            else _warnings.Add("에이전트 커서 창을 만들지 못했습니다: 동작은 같고 보라색 커서만 보이지 않습니다");
        }
    }

    /// <summary>The agent cursor overlay, when the agent pointer is on (null with ui.systemCursor).</summary>
    public AgentCursor? Cursor => _cursor;
    public string PointerDescription => _cfg.Ui.PointerMode == PointerMode.Agent
        ? "에이전트 커서 (사용자 마우스는 그대로)" : "시스템 커서 (에이전트가 마우스를 움직임)";

    public IDesktop Desktop => _desktop;
    public bool IsSimulator => false;
    public bool HooksInstalled => _loop.HooksInstalled;
    public bool ScreenWatchRunning => _watcher?.IsRunning ?? false;
    public IReadOnlyList<string> Warnings => _warnings;
    public (string? App, string? Url) TargetInfo() => (_desktop.LastApp, _desktop.LastUrl);

    public void Wire(ConsoleHost host)
    {
        host.OnActing = acting => _loop.MonitorInput = acting;
        host.OnAttention = _hud.BringToFront;
        if (_cursor is { Available: true } cur) host.OnHint = (rect, _, _) => cur.Hint(rect);
        _loop.UserInput += kind => host.Stop(kind);
        _loop.Hotkey += _hud.BringToFront;
    }

    public string? ReadKey(string target) => CredentialStore.Read(target);
    public void WriteKey(string target, string key) => CredentialStore.Write(target, key);
    public void DeleteKey(string target) => CredentialStore.Delete(target);

    public string? OpenUrl(string url)
    {
        var (_, launcher) = _desktop.FindLauncher("VCF Browser");
        if (launcher == null) return "apps.launchers에 \"VCF Browser\"가 없습니다";
        UiaDesktop.Launch(launcher, url);
        return null;
    }

    public async Task<string?> OpenHudAsync(string url)
    {
        var browser = HudWindow.FindBrowser(_cfg.Ui.BrowserPath);
        if (browser == null) return "Edge/Chrome을 찾을 수 없습니다 (ui.browserPath 설정)";
        _hudOpened = await _hud.OpenAsync(browser, url, _cfg.Ui.Width, _cfg.Ui.Height, _cfg.Ui.AlwaysOnTop, CancellationToken.None).ConfigureAwait(false);
        return _hudOpened ? null : "HUD 창이 제때 열리지 않았습니다";
    }

    public Task<ApproverResult>? VerifyApprover(string caption, string message, string group) =>
        ApproverAuth.PromptAsync(_hud.Handle, caption, message, group);

    public IReadOnlyList<string> ConfigWritableBy(string path)
    {
        try { return ConfigFileAcl.WritableBy(path); }
        catch (Exception ex) { return new[] { "권한을 읽지 못했습니다: " + ex.Message }; }
    }

    public IScreenCapture? CreateCapture(ConsoleConfig cfg) =>
        new GdiScreenCapture(() => _desktop.TargetWindow, _hud.Rect, cfg.Recording.Scope != "screen", () => _cursor?.Rect());

    public void OpenFile(string path)
    {
        using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }

    public bool OpenSettingsWindow(string url) =>
        HudWindow.FindBrowser(_cfg.Ui.BrowserPath) is { } browser && HudWindow.OpenAux(browser, url, 1180, 900);

    public void CloseWindows() => HudWindow.CloseAll();

    public async Task<string?> ApplyConfigElevatedAsync(string payloadFile, string sha256, string target, string resultFile)
    {
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("실행 파일 경로를 알 수 없습니다");
        static string Q(string s) => "\"" + s.Replace("\"", "") + "\"";
        var psi = new System.Diagnostics.ProcessStartInfo(self)
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
            Arguments = $"--apply-config {Q(payloadFile)} --sha256 {sha256} --target {Q(target)} --result {Q(resultFile)}",
        };
        System.Diagnostics.Process? p;
        try { p = System.Diagnostics.Process.Start(psi); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return "관리자 승인(UAC)이 취소되어 저장하지 않았습니다";
        }
        if (p == null) return "관리자 권한으로 실행하지 못했습니다";
        using (p)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return "관리자 권한 저장이 3분 안에 끝나지 않았습니다"; }
        }
        return null;
    }

    public bool HudAlive => !_hudOpened || _hud.Handle != IntPtr.Zero || HudWindow.Find() != null;

    /// <summary>Brings the running console's HUD forward; false when that console has no HUD window.</summary>
    public static bool BringExistingHudToFront()
    {
        if (HudWindow.Find() is not { } h || h == IntPtr.Zero) return false;
        // Restored and put back on the screen: a HUD that is minimised or off-screen is why people start it again.
        HudWindow.Show(h, 460, 760, true);
        return true;
    }

    /// <summary>A native message box: the console is a windowed app with no console, so a startup problem
    /// must be shown, not only logged. Returns true for "Yes".</summary>
    public static bool Alert(string text, bool yesNo = false, bool error = true)
    {
        uint type = (yesNo ? Skydive.Windows.Interop.Native.MB_YESNO : Skydive.Windows.Interop.Native.MB_OK)
                    | (error ? Skydive.Windows.Interop.Native.MB_ICONERROR : Skydive.Windows.Interop.Native.MB_ICONWARNING)
                    | Skydive.Windows.Interop.Native.MB_TOPMOST | Skydive.Windows.Interop.Native.MB_SETFOREGROUND;
        return Skydive.Windows.Interop.Native.MessageBoxW(IntPtr.Zero, text, "Skydive VCF Console", type) == Skydive.Windows.Interop.Native.IDYES;
    }

    public static void EnableDpiAwareness() =>
        Skydive.Windows.Interop.Native.SetProcessDpiAwarenessContext(Skydive.Windows.Interop.Native.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    public void Dispose()
    {
        _watcher?.Dispose();
        _cursor?.Dispose();
        _loop.Dispose();
        _desktop.Dispose();
    }
}
