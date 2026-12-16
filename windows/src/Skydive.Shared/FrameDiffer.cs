using System.Diagnostics;

namespace Skydive;

/// <summary>
/// Finds where and when the screen changes, from a low-resolution luminance stream (LIVE.md §2.4).
/// Each frame is cut into a cols×rows grid and only the mean luminance per tile is kept, so noise (caret
/// blink, video shimmer, anti-aliasing) averages out. A tile counts as changed when its mean moves by more
/// than <see cref="Threshold"/> levels. Port of the macOS host's FrameDiffer; clock-injectable for tests.
/// </summary>
public sealed class FrameDiffer
{
    public int Cols { get; }
    public int Rows { get; }
    public double Threshold { get; }
    public ulong SettleMs { get; }

    private readonly Func<ulong> _clock;
    private readonly object _lock = new();
    private double[]? _previous;
    private int _frameWidth, _frameHeight;
    private double _scale = 1, _originX, _originY;
    private bool[] _dirty;
    private ulong? _lastChangeMs;

    private static readonly Stopwatch Mono = Stopwatch.StartNew();
    public static ulong MonotonicMs() => (ulong)Mono.ElapsedMilliseconds;

    public FrameDiffer(int cols = 32, int rows = 20, double threshold = 3, ulong settleMs = 250, Func<ulong>? clock = null)
    {
        if (cols <= 0 || rows <= 0) throw new ArgumentOutOfRangeException(nameof(cols));
        Cols = cols;
        Rows = rows;
        Threshold = threshold;
        SettleMs = settleMs;
        _clock = clock ?? MonotonicMs;
        _dirty = new bool[cols * rows];
    }

    /// <summary>Feeds one width×height luminance frame (row-major, no padding). <paramref name="scale"/> is
    /// screen pixels per frame pixel, origin the display's top-left. Returns the rectangles ([x,y,w,h], screen
    /// pixels) that changed against the previous frame; the first frame is the baseline and reports nothing.</summary>
    public List<double[]> Feed(int width, int height, ReadOnlySpan<byte> luma, double scale, double originX = 0, double originY = 0)
    {
        if (luma.Length < width * height) throw new ArgumentException("luma buffer smaller than width*height");
        var means = TileMeans(width, height, luma);
        var now = _clock();
        lock (_lock)
        {
            var changed = new bool[Cols * Rows];
            if (_previous != null && _frameWidth == width && _frameHeight == height)
            {
                for (int i = 0; i < means.Length; i++)
                    if (Math.Abs(means[i] - _previous[i]) > Threshold) changed[i] = true;
            }
            else if (_previous != null)
            {
                Array.Fill(changed, true);
            }
            if (_previous == null || Array.IndexOf(changed, true) >= 0) _lastChangeMs = now;
            _previous = means;
            _frameWidth = width;
            _frameHeight = height;
            _scale = scale;
            _originX = originX;
            _originY = originY;
            for (int i = 0; i < changed.Length; i++) if (changed[i]) _dirty[i] = true;
            return Rects(changed);
        }
    }

    /// <summary>Union of everything that changed since the previous call, as merged rectangles; clears it.</summary>
    public List<double[]> TakeDirty()
    {
        lock (_lock)
        {
            var r = Rects(_dirty);
            _dirty = new bool[Cols * Rows];
            return r;
        }
    }

    /// <summary>Milliseconds since the last frame that changed anything; 0 before any frame (never settled).</summary>
    public ulong QuietMs
    {
        get
        {
            ulong? last;
            lock (_lock) last = _lastChangeMs;
            if (last is not ulong l) return 0;
            var now = _clock();
            return now > l ? now - l : 0;
        }
    }

    public bool Settled
    {
        get
        {
            bool seen;
            lock (_lock) seen = _lastChangeMs != null;
            return seen && QuietMs >= SettleMs;
        }
    }

    public bool HasFrames { get { lock (_lock) return _previous != null; } }

    public void Reset()
    {
        lock (_lock)
        {
            _previous = null;
            _lastChangeMs = null;
            _dirty = new bool[Cols * Rows];
        }
    }

    private double[] TileMeans(int width, int height, ReadOnlySpan<byte> px)
    {
        var means = new double[Cols * Rows];
        for (int r = 0; r < Rows; r++)
        {
            int y0 = r * height / Rows, y1 = (r + 1) * height / Rows;
            for (int c = 0; c < Cols; c++)
            {
                int x0 = c * width / Cols, x1 = (c + 1) * width / Cols;
                int n = (x1 - x0) * (y1 - y0);
                if (n <= 0) continue;
                long sum = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * width;
                    for (int x = x0; x < x1; x++) sum += px[row + x];
                }
                means[r * Cols + c] = (double)sum / n;
            }
        }
        return means;
    }

    /// <summary>Horizontal runs per row, stacked onto the rectangle above when both span the same columns.
    /// Caller holds the lock.</summary>
    private List<double[]> Rects(bool[] grid)
    {
        var open = new List<(int c0, int c1, int r0, int r1)>();
        var done = new List<(int c0, int c1, int r0, int r1)>();
        for (int r = 0; r < Rows; r++)
        {
            var runs = new List<(int, int)>();
            int c = 0;
            while (c < Cols)
            {
                if (!grid[r * Cols + c]) { c++; continue; }
                int start = c;
                while (c < Cols && grid[r * Cols + c]) c++;
                runs.Add((start, c - 1));
            }
            var next = new List<(int c0, int c1, int r0, int r1)>();
            foreach (var (c0, c1) in runs)
            {
                int i = open.FindIndex(t => t.c0 == c0 && t.c1 == c1);
                if (i >= 0)
                {
                    var rect = open[i];
                    open.RemoveAt(i);
                    rect.r1 = r;
                    next.Add(rect);
                }
                else next.Add((c0, c1, r, r));
            }
            done.AddRange(open);
            open = next;
        }
        done.AddRange(open);
        if (_frameWidth <= 0 || _frameHeight <= 0) return new List<double[]>();
        return done.OrderBy(t => t.r0).ThenBy(t => t.c0).Select(t =>
        {
            int x0 = t.c0 * _frameWidth / Cols, x1 = (t.c1 + 1) * _frameWidth / Cols;
            int y0 = t.r0 * _frameHeight / Rows, y1 = (t.r1 + 1) * _frameHeight / Rows;
            return new[] { _originX + x0 * _scale, _originY + y0 * _scale, (x1 - x0) * _scale, (y1 - y0) * _scale }
                .Select(v => Math.Round(v * 10) / 10).ToArray();
        }).ToList();
    }
}

/// <summary>Which UI elements make it into an observation when there are more than the budget: page content
/// first, browser chrome keeps a small share, tree (visual) order kept within each group.</summary>
public static class ElementBudget
{
    public static List<int> Select(IReadOnlyList<bool> inWeb, int max, int chromeShare = 40)
    {
        var all = Enumerable.Range(0, inWeb.Count).ToList();
        if (inWeb.Count <= max) return all;
        var web = all.Where(i => inWeb[i]).ToList();
        var other = all.Where(i => !inWeb[i]).ToList();
        if (web.Count == 0) return other.Take(max).ToList();
        int keepOther = Math.Min(Math.Min(other.Count, chromeShare), max);
        int keepWeb = Math.Min(web.Count, max - keepOther);
        keepOther = Math.Min(other.Count, max - keepWeb); // page shorter than its share: give it back
        return other.Take(keepOther).Concat(web.Take(keepWeb)).OrderBy(i => i).ToList();
    }

    /// <summary>A label for a link/button with none of its own: the text inside it, at most 80 chars.</summary>
    public static string DerivedLabel(IEnumerable<string> texts)
    {
        var joined = string.Join(" ", texts.Select(t => t.Trim()).Where(t => t.Length > 0));
        return joined.Length <= 80 ? joined : joined[..80] + "…";
    }

    /// <summary>False when the frame lies entirely outside the visible area. Zero-size frames count as visible.</summary>
    public static bool IsOnScreen(double[]? frame, double[]? visible)
    {
        if (frame is not { Length: 4 } f || visible is not { Length: 4 } v || f[2] <= 0 || f[3] <= 0) return true;
        return f[0] < v[0] + v[2] && f[0] + f[2] > v[0] && f[1] < v[1] + v[3] && f[1] + f[3] > v[1];
    }

    public static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";
}
