namespace Skydive;

/// <summary>"Screenshots" of the simulated desktop: its elements drawn as boxes (no text), so the screenshot
/// trail, its audit records and the timeline report can be exercised on any OS.</summary>
public sealed class SimulatedCapture : IScreenCapture
{
    private readonly SimulatedDesktop _desk;
    public SimulatedCapture(SimulatedDesktop desk) => _desk = desk;

    public CapturedFrame? Capture()
    {
        const int w = 820, h = 620;
        var f = new CapturedFrame(new byte[w * h * 4], w, h, w * 4, 0, 0);
        Imaging.Fill(f, 0, 0, w, h, 0x2A, 0x1E, 0x13);
        foreach (var e in _desk.Elements())
        {
            if (e.Frame is not { Length: 4 } r) continue;
            var (b, g, rr) = e.Role switch
            {
                "window" => ((byte)0x3A, (byte)0x2C, (byte)0x1F),
                "textfield" => ((byte)0xF2, (byte)0xF2, (byte)0xF2),
                "button" => ((byte)0xB8, (byte)0x79, (byte)0x00),
                "link" => ((byte)0xD9, (byte)0xAF, (byte)0x49),
                _ => ((byte)0x88, (byte)0x7A, (byte)0x6B),
            };
            Imaging.Fill(f, r[0] + 10, r[1] + 10, r[2], r[3], b, g, rr);
        }
        // the frames above are drawn 10 px in; report that origin so highlights line up
        return f with { OriginX = -10, OriginY = -10 };
    }
}
