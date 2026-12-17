using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Skydive.Windows.Interop;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>The agent's own on-screen pointer (upstream open-skydive AgentCursor): a purple arrow that glides
/// to each click and scroll, so the operator sees where the agent acts while their own mouse stays theirs.
///
/// A layered, click-through, topmost, no-activate tool window on its own message thread. Its arrow tip is the
/// window's top-left pixel and the window is placed one pixel below-right of the target, so it never covers
/// the point being clicked, and it is disabled (WS_DISABLED), which WindowFromPoint skips: the self-test on a
/// real desktop showed that a transparent layered window still answers hit tests, so a list opening right under
/// the previous click was "covered" by the arrow. It is excluded from screen capture
/// (WDA_EXCLUDEFROMCAPTURE), so screenshots and the screen watcher do not see it; where that is unsupported
/// (before Windows 10 2004 / Server 2022) <see cref="Rect"/> lets the capture blank it instead.
/// It hides itself after a short idle time.</summary>
[SupportedOSPlatform("windows")]
public sealed class AgentCursor : IDisposable
{
    private int Sz = AgentCursorArt.Size;
    private double _scale = 1.0;
    private const uint MsgShow = WM_APP + 1, MsgQuit = WM_APP + 2, MsgHint = WM_APP + 3, MsgHideHint = WM_APP + 4;
    private static readonly UIntPtr GlideTimer = new(1), IdleTimer = new(2), PressTimer = new(3), HintTimer = new(4);
    private IntPtr _ringHwnd;
    private double[]? _hintRect;

    private Thread? _thread;
    private readonly ManualResetEventSlim _ready = new();
    private WndProc? _proc; // kept alive for native code
    private IntPtr _hwnd, _memDc, _bmpNormal, _bmpPressed, _bitsNormal, _bitsPressed;
    private (int X, int Y) _at = (-10_000, -10_000);
    private bool _visible, _pressed;
    private readonly object _lock = new();
    private PointerEvent? _pending;
    private IReadOnlyList<(int X, int Y)> _path = Array.Empty<(int, int)>();
    private int _step;

    public bool Available => _hwnd != IntPtr.Zero;
    /// <summary>True when capture already leaves it out; false when the capture must blank <see cref="Rect"/>.</summary>
    public bool ExcludedFromCapture { get; private set; }
    public bool Visible => _visible;
    public int Shown { get; private set; }

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Run) { IsBackground = true, Name = "skydive-agent-cursor" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(3));
    }

    /// <summary>Glide to the event's point (and flash on a click). Thread-safe, returns immediately.</summary>
    public void Show(PointerEvent e)
    {
        if (_hwnd == IntPtr.Zero) return;
        lock (_lock) _pending = e;
        PostMessage(_hwnd, MsgHideHint, IntPtr.Zero, IntPtr.Zero); // a real click never lands under a ring
        PostMessage(_hwnd, MsgShow, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Guide and rehearsal: glide to the target and draw a ring around it for a few seconds (nothing is clicked).</summary>
    public void Hint(double[] rect)
    {
        if (_hwnd == IntPtr.Zero || rect is not { Length: 4 }) return;
        lock (_lock)
        {
            _hintRect = rect;
            _pending = new PointerEvent(PointerKind.Scroll, (int)Math.Round(rect[0] + rect[2] / 2), (int)Math.Round(rect[1] + rect[3] / 2));
        }
        PostMessage(_hwnd, MsgShow, IntPtr.Zero, IntPtr.Zero);
        PostMessage(_hwnd, MsgHint, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Hide both overlays now (called from any thread before a hit test that landed on them).</summary>
    public void HideNow()
    {
        if (_hwnd != IntPtr.Zero) ShowWindow(_hwnd, SW_HIDE);
        if (_ringHwnd != IntPtr.Zero) ShowWindow(_ringHwnd, SW_HIDE);
        _visible = false;
    }

    /// <summary>The overlay's screen rectangle while visible, for captures that cannot exclude it.</summary>
    public RECT? Rect()
    {
        if (!_visible || ExcludedFromCapture) return null;
        var (x, y) = _at;
        return new RECT { Left = x + 1, Top = y + 1, Right = x + 1 + Sz, Bottom = y + 1 + Sz };
    }

    private void Run()
    {
        try
        {
            var inst = GetModuleHandle(null);
            // The process is per-monitor DPI aware: draw the arrow at the system scale so it is not tiny at 150 %.
            try { _scale = Math.Max(1.0, GetDpiForSystem() / 96.0); } catch (EntryPointNotFoundException) { _scale = 1.0; }
            Sz = AgentCursorArt.SizeFor(_scale);
            _proc = WindowProc;
            var cls = "SkydiveAgentCursor";
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = inst,
                lpszClassName = cls,
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                cls, "Skydive agent cursor", WS_POPUP | WS_DISABLED, 0, 0, Sz, Sz, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) return;
            ExcludedFromCapture = SetWindowDisplayAffinity(_hwnd, WDA_EXCLUDEFROMCAPTURE);
            _ringHwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                cls, "Skydive agent hint", WS_POPUP | WS_DISABLED, 0, 0, 1, 1, IntPtr.Zero, IntPtr.Zero, inst, IntPtr.Zero);
            if (_ringHwnd != IntPtr.Zero) SetWindowDisplayAffinity(_ringHwnd, WDA_EXCLUDEFROMCAPTURE);
            var screen = GetDC(IntPtr.Zero);
            _memDc = CreateCompatibleDC(screen);
            ReleaseDC(IntPtr.Zero, screen);
            _bmpNormal = MakeBitmap(AgentCursorArt.Render(false, _scale), out _bitsNormal);
            _bmpPressed = MakeBitmap(AgentCursorArt.Render(true, _scale), out _bitsPressed);
        }
        finally
        {
            _ready.Set();
        }
        while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }
        if (_bmpNormal != IntPtr.Zero) DeleteObject(_bmpNormal);
        if (_bmpPressed != IntPtr.Zero) DeleteObject(_bmpPressed);
        if (_memDc != IntPtr.Zero) DeleteDC(_memDc);
        if (_ringHwnd != IntPtr.Zero) DestroyWindow(_ringHwnd);
        if (_hwnd != IntPtr.Zero) DestroyWindow(_hwnd);
    }

    private IntPtr MakeBitmap(byte[] bgra, out IntPtr bits) => MakeBitmap(bgra, Sz, Sz, out bits);

    private IntPtr MakeBitmap(byte[] bgra, int width, int height, out IntPtr bits)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down
                biPlanes = 1,
                biBitCount = 32,
            },
        };
        var bmp = CreateDIBSection(_memDc, ref bmi, 0, out bits, IntPtr.Zero, 0);
        if (bmp != IntPtr.Zero && bits != IntPtr.Zero) Marshal.Copy(bgra, 0, bits, bgra.Length);
        return bmp;
    }

    private void Paint()
    {
        var old = SelectObject(_memDc, _pressed ? _bmpPressed : _bmpNormal);
        var dst = new POINT(_at.X + 1, _at.Y + 1);
        var size = new SIZE(Sz, Sz);
        var src = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 /* AC_SRC_ALPHA */ };
        UpdateLayeredWindow(_hwnd, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
        SelectObject(_memDc, old);
        if (!_visible)
        {
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            _visible = true;
        }
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                return HTTRANSPARENT;
            case MsgShow:
            {
                PointerEvent? e;
                lock (_lock) { e = _pending; _pending = null; }
                if (e is not { } ev) return IntPtr.Zero;
                Shown++;
                var to = (ev.X, ev.Y);
                // First appearance starts near the target rather than flying in from a corner.
                var from = _visible ? _at : (ev.X - 40, ev.Y - 30);
                _path = PointerRules.Glide(from, to, PointerRules.GlideSteps(from, to));
                _step = 0;
                _pressed = false;
                if (ev.Kind == PointerKind.Click) SetTimer(hWnd, PressTimer, (uint)(_path.Count * 15 + 10), IntPtr.Zero);
                SetTimer(hWnd, GlideTimer, 15, IntPtr.Zero);
                SetTimer(hWnd, IdleTimer, 2500, IntPtr.Zero);
                return IntPtr.Zero;
            }
            case WM_TIMER when wParam == (IntPtr)(long)GlideTimer.ToUInt64():
                if (_step < _path.Count)
                {
                    _at = _path[_step++];
                    Paint();
                }
                else KillTimer(hWnd, GlideTimer);
                return IntPtr.Zero;
            case WM_TIMER when wParam == (IntPtr)(long)PressTimer.ToUInt64():
                KillTimer(hWnd, PressTimer);
                _pressed = !_pressed;
                Paint();
                if (_pressed) SetTimer(hWnd, PressTimer, 180, IntPtr.Zero); // flash once, then back
                return IntPtr.Zero;
            case WM_TIMER when wParam == (IntPtr)(long)IdleTimer.ToUInt64():
                KillTimer(hWnd, IdleTimer);
                ShowWindow(hWnd, SW_HIDE);
                _visible = false;
                return IntPtr.Zero;
            case MsgHint:
                DrawRing();
                SetTimer(hWnd, HintTimer, 5000, IntPtr.Zero);
                return IntPtr.Zero;
            case MsgHideHint:
            case WM_TIMER when wParam == (IntPtr)(long)HintTimer.ToUInt64():
                KillTimer(hWnd, HintTimer);
                if (_ringHwnd != IntPtr.Zero) ShowWindow(_ringHwnd, SW_HIDE);
                return IntPtr.Zero;
            case MsgQuit:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void DrawRing()
    {
        double[]? r;
        lock (_lock) r = _hintRect;
        if (r == null || _ringHwnd == IntPtr.Zero) return;
        int pad = (int)Math.Round(6 * _scale), th = (int)Math.Round(4 * _scale);
        int w = (int)Math.Round(r[2]) + 2 * pad, h = (int)Math.Round(r[3]) + 2 * pad;
        if (w > 4000 || h > 3000) return;
        var bmp = MakeBitmap(AgentCursorArt.Ring(w, h, th, (int)Math.Round(8 * _scale)), w, h, out _);
        if (bmp == IntPtr.Zero) return;
        var old = SelectObject(_memDc, bmp);
        var dst = new POINT((int)Math.Round(r[0]) - pad, (int)Math.Round(r[1]) - pad);
        var size = new SIZE(w, h);
        var src = new POINT(0, 0);
        var blend = new BLENDFUNCTION { BlendOp = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
        UpdateLayeredWindow(_ringHwnd, IntPtr.Zero, ref dst, ref size, _memDc, ref src, 0, ref blend, ULW_ALPHA);
        SelectObject(_memDc, old);
        DeleteObject(bmp);
        ShowWindow(_ringHwnd, SW_SHOWNOACTIVATE);
        SetWindowPos(_ringHwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void Dispose()
    {
        if (_hwnd != IntPtr.Zero) PostMessage(_hwnd, MsgQuit, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1000);
    }
}
