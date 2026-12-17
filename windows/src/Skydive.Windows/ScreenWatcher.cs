using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>
/// Watches the primary display at a few frames per second through GDI (no permission prompt on Windows):
/// each frame is shrunk to 320 px wide, turned into luminance and fed to <see cref="FrameDiffer"/>. That gives
/// the changed regions an observation carries and "settled" for <c>request_observation{settle:true}</c>.
/// The HUD's own rectangle is masked out (its log would never settle) and the cursor is not captured.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ScreenWatcher : IDisposable
{
    public const int FrameWidth = 320;

    private readonly FrameDiffer _differ = new();
    private readonly int _intervalMs;
    private readonly CancellationTokenSource _cts = new();
    private Thread? _thread;
    private long _frames;

    /// <summary>Screen rectangle to ignore (the HUD); polled every frame.</summary>
    public Func<RECT?> Exclude { get; set; } = () => null;
    /// <summary>A second area to ignore: the agent cursor where capture cannot leave it out by itself.</summary>
    public Func<RECT?> ExcludeAlso { get; set; } = () => null;

    public bool IsRunning => _thread is { IsAlive: true };
    public long Frames => Interlocked.Read(ref _frames);
    public string? LastError { get; private set; }

    public ScreenWatcher(int fps = 4) => _intervalMs = 1000 / Math.Clamp(fps, 1, 15);

    public void Start()
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "skydive-screen", Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    public List<double[]> TakeDirty() => _differ.TakeDirty();

    /// <summary>Waits until no tile changed for the settle time, at least one new frame after the call (the change
    /// an action causes shows only in a later frame); at most <paramref name="maxMs"/>.</summary>
    public async Task<ulong> WaitForSettleAsync(ulong maxMs, CancellationToken ct)
    {
        var start = FrameDiffer.MonotonicMs();
        var startFrames = Frames;
        while (FrameDiffer.MonotonicMs() - start < maxMs)
        {
            if (Frames > startFrames && _differ.Settled) break;
            await Task.Delay(40, ct).ConfigureAwait(false);
        }
        return FrameDiffer.MonotonicMs() - start;
    }

    private void Loop()
    {
        int sw = 0, sh = 0, fh = 0;
        IntPtr memDc = IntPtr.Zero, dib = IntPtr.Zero, bits = IntPtr.Zero, old = IntPtr.Zero;
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var t0 = Environment.TickCount64;
                int w = GetSystemMetrics(SM_CXSCREEN), h = GetSystemMetrics(SM_CYSCREEN);
                if (w <= 0 || h <= 0) { Thread.Sleep(500); continue; }
                if (w != sw || h != sh)
                {
                    // Display reconfigured: new buffers, and the differ treats it as a change everywhere.
                    if (memDc != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(dib); DeleteDC(memDc); }
                    sw = w; sh = h;
                    fh = Math.Max(1, (int)Math.Round(FrameWidth * (double)h / w));
                    var screen = GetDC(IntPtr.Zero);
                    memDc = CreateCompatibleDC(screen);
                    var bmi = new BITMAPINFO { bmiHeader = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = FrameWidth, biHeight = -fh, biPlanes = 1, biBitCount = 32 } };
                    dib = CreateDIBSection(screen, ref bmi, DIB_RGB_COLORS, out bits, IntPtr.Zero, 0);
                    ReleaseDC(IntPtr.Zero, screen);
                    old = SelectObject(memDc, dib);
                    SetStretchBltMode(memDc, HALFTONE);
                    SetBrushOrgEx(memDc, 0, 0, IntPtr.Zero);
                }
                var src = GetDC(IntPtr.Zero);
                bool ok = StretchBlt(memDc, 0, 0, FrameWidth, fh, src, 0, 0, sw, sh, SRCCOPY);
                ReleaseDC(IntPtr.Zero, src);
                if (ok && bits != IntPtr.Zero)
                {
                    var luma = new byte[FrameWidth * fh];
                    unsafe
                    {
                        byte* p = (byte*)bits;
                        for (int i = 0; i < luma.Length; i++)
                        {
                            int o = i * 4;
                            luma[i] = (byte)((p[o] * 29 + p[o + 1] * 150 + p[o + 2] * 77) >> 8);
                        }
                    }
                    double scale = (double)sw / FrameWidth;
                    foreach (var ex in new[] { Exclude(), ExcludeAlso() })
                    {
                        if (ex is not { } r) continue;
                        int x0 = Math.Max(0, (int)(r.Left / scale)), x1 = Math.Min(FrameWidth, (int)Math.Ceiling(r.Right / scale));
                        int y0 = Math.Max(0, (int)(r.Top / scale)), y1 = Math.Min(fh, (int)Math.Ceiling(r.Bottom / scale));
                        for (int y = y0; y < y1; y++) Array.Clear(luma, y * FrameWidth + x0, Math.Max(0, x1 - x0));
                    }
                    _differ.Feed(FrameWidth, fh, luma, scale);
                    Interlocked.Increment(ref _frames);
                }
                var spent = (int)(Environment.TickCount64 - t0);
                _cts.Token.WaitHandle.WaitOne(Math.Max(10, _intervalMs - spent));
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        finally
        {
            if (memDc != IntPtr.Zero) { SelectObject(memDc, old); DeleteObject(dib); DeleteDC(memDc); }
        }
    }

    /// <summary>A JPEG of a screen rectangle, at most <paramref name="maxWidth"/> wide, base64.</summary>
    public static string? CropJpegBase64(double[] rect, int maxWidth = 512, int quality = 70)
    {
        int x = (int)rect[0], y = (int)rect[1], w = Math.Max(1, (int)rect[2]), h = Math.Max(1, (int)rect[3]);
        double s = w > maxWidth ? (double)maxWidth / w : 1;
        int ow = Math.Max(1, (int)(w * s)), oh = Math.Max(1, (int)(h * s));
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmi = new BITMAPINFO { bmiHeader = new BITMAPINFOHEADER { biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = ow, biHeight = -oh, biPlanes = 1, biBitCount = 32 } };
        var dib = CreateDIBSection(screen, ref bmi, DIB_RGB_COLORS, out var bits, IntPtr.Zero, 0);
        var old = SelectObject(mem, dib);
        try
        {
            SetStretchBltMode(mem, HALFTONE);
            SetBrushOrgEx(mem, 0, 0, IntPtr.Zero);
            if (!StretchBlt(mem, 0, 0, ow, oh, screen, x, y, w, h, SRCCOPY)) return null;
            var buf = new byte[ow * oh * 4];
            Marshal.Copy(bits, buf, 0, buf.Length);
            return Convert.ToBase64String(JpegEncoder.EncodeBgra(buf, ow, oh, ow * 4, quality));
        }
        finally
        {
            SelectObject(mem, old);
            DeleteObject(dib);
            DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _thread?.Join(1000);
    }
}
