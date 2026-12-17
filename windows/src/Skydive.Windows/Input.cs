using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Skydive.Policy;
using Skydive.Windows.Interop;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>Real mouse and keyboard input through SendInput. Every event carries <see cref="Tag"/> in
/// dwExtraInfo, so the input monitor can tell the agent's input from the user's.</summary>
[SupportedOSPlatform("windows")]
public sealed class InputInjector
{
    public static readonly IntPtr Tag = new(0x5D1E5D1E);

    /// <summary>Set while the injector sends, so a monitor that sees an event without the tag (some
    /// remote-desktop stacks drop dwExtraInfo) can still tell it apart.</summary>
    public static volatile bool Injecting;

    private static void Send(params INPUT[] inputs)
    {
        Injecting = true;
        try
        {
            uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
            if (sent != inputs.Length)
                throw new InvalidOperationException($"SendInput blocked (error {Marshal.GetLastWin32Error()}); the target may run elevated or the session is locked");
        }
        finally
        {
            Injecting = false;
        }
    }

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, int data = 0) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = unchecked((uint)data), dwFlags = flags, dwExtraInfo = Tag } },
    };

    private static INPUT Key(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                dwFlags = (up ? KEYEVENTF_KEYUP : 0) | (KeyChord.IsExtended(vk) ? KEYEVENTF_EXTENDEDKEY : 0),
                dwExtraInfo = Tag,
            },
        },
    };

    private static INPUT Unicode(char c, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = 0, wScan = c, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0), dwExtraInfo = Tag } },
    };

    /// <summary>Absolute coordinates over the whole virtual desktop (all monitors), 0..65535.</summary>
    private static (int X, int Y) Normalise(int x, int y)
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = Math.Max(2, GetSystemMetrics(SM_CXVIRTUALSCREEN)), vh = Math.Max(2, GetSystemMetrics(SM_CYVIRTUALSCREEN));
        return ((int)Math.Round((x - vx) * 65535.0 / (vw - 1)), (int)Math.Round((y - vy) * 65535.0 / (vh - 1)));
    }

    public void MoveTo(int x, int y)
    {
        var (nx, ny) = Normalise(x, y);
        Send(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny));
    }

    public void Click(int x, int y)
    {
        var (nx, ny) = Normalise(x, y);
        const uint abs = MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
        Send(Mouse(MOUSEEVENTF_MOVE | abs, nx, ny), Mouse(MOUSEEVENTF_LEFTDOWN | abs, nx, ny), Mouse(MOUSEEVENTF_LEFTUP | abs, nx, ny));
    }

    /// <summary>Protocol: positive dy scrolls content down (towards the end); a wheel notch down is negative.</summary>
    public void Scroll(int x, int y, int dy, int dx = 0)
    {
        MoveTo(x, y);
        if (dy != 0) Send(Mouse(MOUSEEVENTF_WHEEL, data: -Math.Clamp(dy, -50, 50) * 120));
        if (dx != 0) Send(Mouse(MOUSEEVENTF_HWHEEL, data: Math.Clamp(dx, -50, 50) * 120));
    }

    /// <summary>Whether the user holds a mouse button right now (dragging, selecting): a click of ours in
    /// between would break their gesture, so agent-pointer clicks wait for it.</summary>
    public static bool UserButtonDown =>
        (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_RBUTTON) & 0x8000) != 0 || (GetAsyncKeyState(VK_MBUTTON) & 0x8000) != 0;

    /// <summary>A real click at (x, y), then the cursor goes back to where the user had it (agent pointer).
    /// Chromium only takes real input, so the cursor visits the target for ~15 ms. The move back is tagged,
    /// so it is not a takeover.</summary>
    public void ClickRestoringCursor(int x, int y)
    {
        bool saved = GetCursorPos(out var home);
        Click(x, y);
        RestoreCursor(saved, home, x, y);
    }

    /// <summary>A wheel scroll at (x, y) that leaves the user's cursor where it was (agent pointer).</summary>
    public void ScrollRestoringCursor(int x, int y, int dy, int dx = 0)
    {
        bool saved = GetCursorPos(out var home);
        Scroll(x, y, dy, dx);
        RestoreCursor(saved, home, x, y);
    }

    private void RestoreCursor(bool saved, POINT home, int x, int y)
    {
        if (!saved || (home.X == x && home.Y == y)) return;
        Thread.Sleep(15); // let the target read the button-up at the click point first
        MoveTo(home.X, home.Y);
    }

    public void Chord(IReadOnlyList<ushort> vks)
    {
        var list = new List<INPUT>();
        foreach (var vk in vks) list.Add(Key(vk, false));
        for (int i = vks.Count - 1; i >= 0; i--) list.Add(Key(vks[i], true));
        Send(list.ToArray());
    }

    public void TapKey(ushort vk) => Chord(new[] { vk });

    /// <summary>Types text as Unicode key events; \n presses Enter and \t Tab (posting the characters would not
    /// submit a form). Sent in small batches so slow web inputs keep up.</summary>
    public async Task TypeAsync(string text, CancellationToken ct)
    {
        var batch = new List<INPUT>();
        void Flush()
        {
            if (batch.Count == 0) return;
            Send(batch.ToArray());
            batch.Clear();
        }
        foreach (var c in text)
        {
            ct.ThrowIfCancellationRequested();
            if (c == '\r') continue;
            if (c is '\n' or '\t')
            {
                Flush();
                TapKey(c == '\n' ? (ushort)0x0D : (ushort)0x09);
                await Task.Delay(30, ct).ConfigureAwait(false);
                continue;
            }
            batch.Add(Unicode(c, false));
            batch.Add(Unicode(c, true));
            if (batch.Count >= 32)
            {
                Flush();
                await Task.Delay(8, ct).ConfigureAwait(false);
            }
        }
        Flush();
    }
}

/// <summary>
/// One Win32 message-loop thread for everything that needs one: the global hotkey, low-level mouse and
/// keyboard hooks (user takeover) and foreground-window tracking (which window the agent works in while the
/// user types into the HUD).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class Win32Loop : IDisposable
{
    private const int HotkeyId = 0x5D1E;
    private Thread? _thread;
    private uint _threadId;
    private readonly ManualResetEventSlim _started = new();
    private IntPtr _kbHook, _mouseHook, _winEventHook;
    // Delegates passed to native code must outlive the hooks.
    private LowLevelProc? _kbProc, _mouseProc;
    private WinEventProc? _winEventProc;
    private POINT _mouseAnchor;
    private bool _anchorSet;
    private long _lastInjectTicks;

    /// <summary>Windows that belong to the console itself (the HUD); never a target, input there is not a takeover.</summary>
    public Func<IntPtr, bool> IsOwnWindow { get; set; } = _ => false;
    /// <summary>Screen rectangle of the HUD, for "the user clicked the HUD" (not a takeover).</summary>
    public Func<RECT?> OwnRect { get; set; } = () => null;

    public event Action<string>? UserInput;
    public event Action? Hotkey;
    public event Action<IntPtr>? ForegroundChanged;

    public IntPtr LastForeignForeground { get; private set; }
    public string? HotkeyError { get; private set; }
    public bool HooksInstalled { get; private set; }

    /// <summary>Agent pointer (default): moving the mouse is not a takeover. System: it is (shared cursor).</summary>
    public PointerMode Pointer { get; set; } = PointerMode.Agent;

    /// <summary>Start watching for takeover. Off while nothing runs, so idle typing costs nothing.</summary>
    public volatile bool MonitorInput;

    public void Start(KeyChord? hotkey)
    {
        _thread = new Thread(() => Run(hotkey)) { IsBackground = true, Name = "skydive-win32" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _started.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>Call right after the injector sent input, so mouse-move deltas it caused are not the user's.</summary>
    public void NoteInjected()
    {
        Interlocked.Exchange(ref _lastInjectTicks, Environment.TickCount64);
        _anchorSet = false;
    }

    private void Run(KeyChord? hotkey)
    {
        _threadId = GetCurrentThreadId();
        var hmod = GetModuleHandle(null);
        _kbProc = KeyboardHook;
        _mouseProc = MouseHook;
        _winEventProc = OnWinEvent;
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, hmod, 0);
        _mouseHook = SetWindowsHookEx(WH_MOUSE_LL, _mouseProc, hmod, 0);
        HooksInstalled = _kbHook != IntPtr.Zero && _mouseHook != IntPtr.Zero;
        _winEventHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, _winEventProc, 0, 0, WINEVENT_OUTOFCONTEXT);
        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && !IsOwnWindow(fg)) LastForeignForeground = fg;
        if (hotkey?.ToVirtualKeys() is { } vks)
        {
            uint mods = MOD_NOREPEAT;
            foreach (var m in hotkey.Modifiers)
                mods |= m switch { "ctrl" or "cmd" => MOD_CONTROL, "alt" => MOD_ALT, "shift" => MOD_SHIFT, _ => MOD_WIN };
            if (!RegisterHotKey(IntPtr.Zero, HotkeyId, mods, vks[^1]))
                HotkeyError = $"단축키 {hotkey.Normalised} 등록 실패 (다른 프로그램이 사용 중, 오류 {Marshal.GetLastWin32Error()})";
        }
        _started.Set();
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (msg.message == WM_HOTKEY && (int)msg.wParam == HotkeyId) ThreadPool.QueueUserWorkItem(_ => Hotkey?.Invoke());
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        UnregisterHotKey(IntPtr.Zero, HotkeyId);
        if (_kbHook != IntPtr.Zero) UnhookWindowsHookEx(_kbHook);
        if (_mouseHook != IntPtr.Zero) UnhookWindowsHookEx(_mouseHook);
        if (_winEventHook != IntPtr.Zero) UnhookWinEvent(_winEventHook);
    }

    private bool RecentlyInjected => InputInjector.Injecting || Environment.TickCount64 - Interlocked.Read(ref _lastInjectTicks) < 60;

    private IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && MonitorInput && (wParam == WM_KEYDOWN || wParam == WM_SYSKEYDOWN))
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (k.dwExtraInfo != InputInjector.Tag && !RecentlyInjected && !IsOwnWindow(GetForegroundWindow()))
                Raise("keyboard");
        }
        return CallNextHookEx(_kbHook, code, wParam, lParam);
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && MonitorInput)
        {
            var m = Marshal.PtrToStructure<MSLLHOOKSTRUCT>(lParam);
            bool ours = m.dwExtraInfo == InputInjector.Tag || RecentlyInjected;
            bool overHud = OwnRect() is { } r && r.Contains(m.pt.X, m.pt.Y);
            int msg = (int)wParam;
            if (!ours && !overHud)
            {
                var activity = msg switch
                {
                    WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN => MouseActivity.Button,
                    WM_MOUSEWHEEL or WM_MOUSEHWHEEL => MouseActivity.Wheel,
                    WM_MOUSEMOVE => MouseActivity.Move,
                    _ => MouseActivity.Other,
                };
                int moved = 0;
                if (activity == MouseActivity.Move)
                {
                    if (!_anchorSet) { _mouseAnchor = m.pt; _anchorSet = true; }
                    moved = Math.Abs(m.pt.X - _mouseAnchor.X) + Math.Abs(m.pt.Y - _mouseAnchor.Y);
                }
                // With the agent's own pointer a plain move is the user using their mouse, not a takeover.
                if (PointerRules.IsTakeover(activity, Pointer, moved)) Raise("mouse");
            }
            else if (ours) _anchorSet = false;
        }
        return CallNextHookEx(_mouseHook, code, wParam, lParam);
    }

    private void Raise(string kind)
    {
        _anchorSet = false;
        // Hooks must return fast; the session call goes to the pool.
        ThreadPool.QueueUserWorkItem(_ => UserInput?.Invoke(kind));
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (evt != EVENT_SYSTEM_FOREGROUND || hwnd == IntPtr.Zero) return;
        if (!IsOwnWindow(hwnd)) LastForeignForeground = hwnd;
        ThreadPool.QueueUserWorkItem(_ => ForegroundChanged?.Invoke(hwnd));
    }

    public void Dispose()
    {
        if (_threadId != 0) PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1000);
    }
}

/// <summary>The API key in Windows Credential Manager (generic credential, this user, this machine only).</summary>
[SupportedOSPlatform("windows")]
public static class CredentialStore
{
    public static string? Read(string target)
    {
        if (!CredRead(target, CRED_TYPE_GENERIC, 0, out var p)) return null;
        try
        {
            var c = Marshal.PtrToStructure<CREDENTIAL>(p);
            if (c.CredentialBlob == IntPtr.Zero || c.CredentialBlobSize == 0) return null;
            return Marshal.PtrToStringUni(c.CredentialBlob, (int)c.CredentialBlobSize / 2);
        }
        finally
        {
            CredFree(p);
        }
    }

    public static void Write(string target, string secret)
    {
        var blob = Marshal.StringToCoTaskMemUni(secret);
        try
        {
            var c = new CREDENTIAL
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = target,
                CredentialBlob = blob,
                CredentialBlobSize = (uint)(secret.Length * 2),
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = Environment.UserName,
                Comment = "Skydive VCF Console — LLM API key",
            };
            if (!CredWrite(ref c, 0)) throw new InvalidOperationException($"CredWrite failed ({Marshal.GetLastWin32Error()})");
        }
        finally
        {
            // Zero the unmanaged copy before freeing it.
            for (int i = 0; i < secret.Length * 2; i++) Marshal.WriteByte(blob, i, 0);
            Marshal.FreeCoTaskMem(blob);
        }
    }

    public static bool Delete(string target) => CredDelete(target, CRED_TYPE_GENERIC, 0);
}
