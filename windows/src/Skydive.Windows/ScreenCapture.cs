using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>GDI capture for the screenshot trail: the target window's rectangle (or the whole virtual desktop),
/// with the console's own HUD blanked out so the trail shows only what the agent worked on.</summary>
[SupportedOSPlatform("windows")]
public sealed class GdiScreenCapture : IScreenCapture
{
    private readonly Func<IntPtr> _target;
    private readonly Func<RECT?> _hud;
    private readonly bool _windowOnly;
    private readonly Func<RECT?> _overlay;

    /// <param name="overlay">The agent cursor's rectangle when capture cannot exclude it on its own (older Windows).</param>
    public GdiScreenCapture(Func<IntPtr> target, Func<RECT?> hud, bool windowOnly, Func<RECT?>? overlay = null)
    {
        _target = target;
        _hud = hud;
        _windowOnly = windowOnly;
        _overlay = overlay ?? (() => null);
    }

    public CapturedFrame? Capture()
    {
        int vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        int vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
        int x = vx, y = vy, w = vw, h = vh;
        var hwnd = _target();
        if (_windowOnly && hwnd != IntPtr.Zero && IsWindow(hwnd) && !IsIconic(hwnd) && GetWindowRect(hwnd, out var r))
        {
            // clip the window to the desktop (maximised windows overhang by a few pixels)
            int x0 = Math.Max(vx, r.Left), y0 = Math.Max(vy, r.Top), x1 = Math.Min(vx + vw, r.Right), y1 = Math.Min(vy + vh, r.Bottom);
            if (x1 - x0 >= 16 && y1 - y0 >= 16) { x = x0; y = y0; w = x1 - x0; h = y1 - y0; }
        }
        if (w <= 0 || h <= 0) return null;
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO { bmiHeader = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 } };
        var dib = CreateDIBSection(screen, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        try
        {
            if (dib == IntPtr.Zero || !BitBlt(mem, 0, 0, w, h, screen, x, y, SRCCOPY | CAPTUREBLT)) return null;
            var buf = new byte[w * h * 4];
            Marshal.Copy(bits, buf, 0, buf.Length);
            var frame = new CapturedFrame(buf, w, h, w * 4, x, y);
            if (_hud() is { } hud) Imaging.Fill(frame, hud.Left - x, hud.Top - y, hud.Width, hud.Height, 0x1C, 0x14, 0x0C);
            if (_overlay() is { } o) Imaging.Fill(frame, o.Left - x, o.Top - y, o.Width, o.Height, 0x1C, 0x14, 0x0C);
            return frame;
        }
        finally
        {
            SelectObject(mem, old);
            if (dib != IntPtr.Zero) DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }
}
