namespace Skydive;

/// <summary>How the agent's clicks and scrolls reach the screen (upstream open-skydive "agent pointer",
/// docs/LIVE.md §2.4).
/// <list type="bullet">
/// <item><c>Agent</c> (default): native controls are driven through UI Automation patterns, so the system
/// cursor never moves. Web content (Edge/Chrome) only takes real input, so a click or scroll there is a
/// real one whose cursor is put straight back where the user had it (it visits the target for ~15 ms),
/// and nothing is clicked while the user holds a mouse button. A purple agent cursor, which screenshots
/// and the screen watcher do not see, glides to each click and scroll. Just moving the mouse is not a
/// takeover; clicks, the wheel and keys still are.</item>
/// <item><c>System</c>: the earlier behaviour: real events that move the cursor and leave it there, and a
/// mouse move of more than 12 px takes over (the cursor is shared, so the agent must step back).</item>
/// </list></summary>
public enum PointerMode { Agent, System }

public enum PointerKind { Click, Scroll }

/// <summary>Where the agent's pointer acted, for the on-screen agent cursor.</summary>
public readonly record struct PointerEvent(PointerKind Kind, int X, int Y);

public static class PointerRules
{
    public static PointerMode Parse(bool systemCursor) => systemCursor ? PointerMode.System : PointerMode.Agent;

    /// <summary>Whether a real (not injected) mouse event while the agent acts is the user taking over.
    /// <paramref name="moved"/> is the distance travelled since the last anchor, for moves.</summary>
    public static bool IsTakeover(MouseActivity activity, PointerMode mode, int moved = 0) => activity switch
    {
        MouseActivity.Button or MouseActivity.Wheel => true,
        MouseActivity.Move => mode == PointerMode.System && moved > 12,
        _ => false,
    };

    /// <summary>Ease-out cubic path from <paramref name="from"/> to <paramref name="to"/> in <paramref name="steps"/>
    /// steps; the last point is exactly the target.</summary>
    public static IReadOnlyList<(int X, int Y)> Glide((int X, int Y) from, (int X, int Y) to, int steps)
    {
        steps = Math.Max(1, steps);
        var list = new List<(int, int)>(steps);
        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps, e = 1 - Math.Pow(1 - t, 3);
            list.Add(((int)Math.Round(from.X + (to.X - from.X) * e), (int)Math.Round(from.Y + (to.Y - from.Y) * e)));
        }
        return list;
    }

    /// <summary>Steps for a glide: short hops are quick, long ones take up to ~200 ms at 15 ms a step.</summary>
    public static int GlideSteps((int X, int Y) from, (int X, int Y) to)
    {
        double d = Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2));
        return (int)Math.Clamp(d / 60, 3, 13);
    }
}

public enum MouseActivity { Move, Button, Wheel, Other }

/// <summary>The agent cursor's picture: an arrow whose tip is pixel (0,0), so the window never covers the
/// point being clicked (hit tests at the target stay the target's). Purple fill, white outline, soft shadow;
/// BGRA, premultiplied alpha, top-down rows, as UpdateLayeredWindow wants.</summary>
public static class AgentCursorArt
{
    public const int Size = 32;

    // Arrow outline in a 20×28 design grid, tip at (0,0).
    private static readonly (double X, double Y)[] Arrow =
    {
        (0, 0), (0, 21), (4.8, 16.6), (8.2, 24.6), (12.8, 22.6), (9.4, 15), (15.6, 15),
    };

    /// <summary>Pixel size of the picture at a display scale (1.0 = 96 DPI), so the arrow keeps its size on
    /// high-DPI screens.</summary>
    public static int SizeFor(double scale) => (int)Math.Ceiling(Size * Math.Clamp(scale, 1.0, 4.0));

    public static byte[] Render(bool pressed) => Render(pressed, 1.0);

    public static byte[] Render(bool pressed, double scale)
    {
        scale = Math.Clamp(scale, 1.0, 4.0);
        int n = SizeFor(scale);
        var px = new byte[n * n * 4];
        // Fill colour: violet; brighter while "pressed" (the click itself).
        (byte R, byte G, byte B) fill = pressed ? ((byte)0xB0, (byte)0x7C, (byte)0xFF) : ((byte)0x7C, (byte)0x3A, (byte)0xED);
        const int ss = 4; // supersampling per axis
        for (int y = 0; y < n; y++)
        for (int x = 0; x < n; x++)
        {
            int inFill = 0, inEdge = 0, inShadow = 0;
            for (int sy = 0; sy < ss; sy++)
            for (int sx = 0; sx < ss; sx++)
            {
                double fx = (x + (sx + 0.5) / ss) / scale, fy = (y + (sy + 0.5) / ss) / scale;
                double d = SignedDistance(fx, fy);
                if (d <= -0.9) inFill++;
                else if (d <= 0.6) inEdge++;
                else if (SignedDistance(fx - 1, fy - 1.5) <= 0.6) inShadow++;
            }
            double total = ss * ss;
            double aFill = inFill / total, aEdge = inEdge / total, aShadow = inShadow / total * 0.22;
            double a = Math.Min(1, aFill + aEdge + aShadow);
            if (a <= 0) continue;
            // Premultiplied colour = Σ coverage·colour.
            double r = aFill * fill.R + aEdge * 255, g = aFill * fill.G + aEdge * 255, b = aFill * fill.B + aEdge * 255;
            int i = (y * n + x) * 4;
            px[i] = (byte)Math.Min(255, Math.Round(b));
            px[i + 1] = (byte)Math.Min(255, Math.Round(g));
            px[i + 2] = (byte)Math.Min(255, Math.Round(r));
            px[i + 3] = (byte)Math.Round(a * 255);
        }
        return px;
    }

    /// <summary>Negative inside the arrow, positive outside: distance to the outline (approximate sign by
    /// even-odd rule).</summary>
    private static double SignedDistance(double x, double y)
    {
        double best = double.MaxValue;
        bool inside = false;
        for (int i = 0, j = Arrow.Length - 1; i < Arrow.Length; j = i++)
        {
            var (ax, ay) = Arrow[j];
            var (bx, by) = Arrow[i];
            if ((by > y) != (ay > y) && x < (ax - bx) * (y - by) / (ay - by) + bx) inside = !inside;
            double vx = bx - ax, vy = by - ay, wx = x - ax, wy = y - ay;
            double t = Math.Clamp((wx * vx + wy * vy) / (vx * vx + vy * vy), 0, 1);
            double dx = wx - t * vx, dy = wy - t * vy;
            best = Math.Min(best, Math.Sqrt(dx * dx + dy * dy));
        }
        return inside ? -best : best;
    }

    /// <summary>A rounded ring around a target (guide and rehearsal modes): violet, soft edge, transparent inside;
    /// BGRA premultiplied, <paramref name="w"/> × <paramref name="h"/> pixels including the ring.</summary>
    public static byte[] Ring(int w, int h, int thickness = 4, int radius = 8)
    {
        w = Math.Max(w, 2 * thickness + 2); h = Math.Max(h, 2 * thickness + 2);
        var px = new byte[w * h * 4];
        double rOut = Math.Min(radius + thickness, Math.Min(w, h) / 2.0);
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            // Signed distance to the outer rounded rectangle; the ring is the band [-thickness, 0].
            double cx = Math.Clamp(x + 0.5, rOut, w - rOut), cy = Math.Clamp(y + 0.5, rOut, h - rOut);
            double d = Math.Sqrt(Math.Pow(x + 0.5 - cx, 2) + Math.Pow(y + 0.5 - cy, 2)) - rOut;
            if (d > 0.5 || d < -thickness - 0.5) continue;
            double a = Math.Clamp(0.5 - d, 0, 1) * Math.Clamp(d + thickness + 0.5, 0, 1);
            int i = (y * w + x) * 4;
            px[i] = (byte)Math.Round(0xED * a); px[i + 1] = (byte)Math.Round(0x3A * a); px[i + 2] = (byte)Math.Round(0x7C * a); px[i + 3] = (byte)Math.Round(255 * a);
        }
        return px;
    }
}
