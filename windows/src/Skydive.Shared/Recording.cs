using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Skydive;

/// <summary>A captured screen area: 32-bit BGRA pixels and where they sit on the screen (to place highlights).</summary>
public sealed record CapturedFrame(byte[] Bgra, int Width, int Height, int Stride, double OriginX, double OriginY);

/// <summary>Takes a picture of what the agent works on (the target window, or the screen).</summary>
public interface IScreenCapture
{
    CapturedFrame? Capture();
}

/// <summary>
/// Screenshot trail of a session, in timeline order. Every step gets a picture: the command, what the agent saw
/// (each observation), each action just before it runs (its target outlined in red), confirmation requests, takeovers
/// and the result. Files are numbered per session (<c>0007_163012-345_action.jpg</c>) under
/// <c>shots\yyyy-MM-dd\&lt;session&gt;</c>; each is recorded in the audit trail with its SHA-256, so a replaced or deleted
/// picture is detectable through the audit hash chain.
/// The screen is grabbed synchronously (it must show the moment before the action); scaling, JPEG encoding and
/// writing happen on a background queue so the agent does not wait for them.
/// </summary>
public sealed class ShotRecorder : IAsyncDisposable
{
    public sealed record Options(int MaxWidth = 1600, int Quality = 60);

    private sealed record Job(int Seq, string Kind, string Label, DateTimeOffset At, CapturedFrame Frame, double[]? Highlight, string File, IReadOnlyList<double[]>? Masks, double[]? Crop = null);

    private readonly IScreenCapture _capture;
    private readonly AuditLog? _audit;
    private readonly Options _opt;
    private readonly Func<DateTimeOffset> _now;
    private readonly Channel<Job> _queue = Channel.CreateBounded<Job>(new BoundedChannelOptions(64) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
    private readonly Task _worker;
    private int _seq;
    private int _dropped;
    private int _done; // written (or failed) and recorded in the audit trail

    public string SessionDir { get; }
    public string Session { get; }
    public int Dropped => _dropped;
    /// <summary>Called on the worker when a picture is on disk (file name only).</summary>
    public Action<string, string>? Saved { get; set; }

    public ShotRecorder(string root, string session, IScreenCapture capture, AuditLog? audit, Options? options = null, Func<DateTimeOffset>? now = null)
    {
        _capture = capture;
        _audit = audit;
        _opt = options ?? new Options();
        _now = now ?? (() => DateTimeOffset.Now);
        Session = session;
        SessionDir = Path.Combine(root, _now().ToString("yyyy-MM-dd"), session);
        Directory.CreateDirectory(SessionDir);
        _worker = Task.Run(WorkAsync);
    }

    /// <summary>Grabs the screen now and queues the picture; returns its file name (the timeline key), or null
    /// when nothing could be captured. <paramref name="highlight"/> is a screen rectangle [x,y,w,h] to outline.</summary>
    /// <summary><paramref name="masks"/>: screen rectangles blacked out before saving (password fields).</summary>
    /// <param name="crop">Screen rectangle to keep (a close-up of the target for an approval card); null = whole picture.</param>
    public string? Shot(string kind, string label = "", double[]? highlight = null, IReadOnlyList<double[]>? masks = null, double[]? crop = null)
    {
        CapturedFrame? frame;
        try { frame = _capture.Capture(); } catch (Exception) { frame = null; }
        if (frame == null) return null;
        var at = _now();
        var seq = Interlocked.Increment(ref _seq);
        var safeKind = new string(kind.Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        var file = $"{seq:0000}_{at:HHmmss-fff}_{safeKind}.jpg";
        if (!_queue.Writer.TryWrite(new Job(seq, kind, label, at, frame, highlight, file, masks, crop)))
        {
            Interlocked.Increment(ref _dropped);
            return null;
        }
        return file;
    }

    private async Task WorkAsync()
    {
        await foreach (var job in _queue.Reader.ReadAllAsync())
        {
            try
            {
                var f = job.Frame;
                foreach (var m in job.Masks ?? Array.Empty<double[]>())
                    if (m is { Length: 4 }) Imaging.Fill(f, m[0] - f.OriginX - 2, m[1] - f.OriginY - 2, m[2] + 4, m[3] + 4, 0, 0, 0);
                if (job.Highlight is { Length: 4 } h) Imaging.StrokeRect(f, h[0] - f.OriginX, h[1] - f.OriginY, h[2], h[3], 3);
                if (job.Crop is { Length: 4 } c) f = Imaging.Crop(f, c[0] - f.OriginX, c[1] - f.OriginY, c[2], c[3]);
                var small = Imaging.FitWidth(f, job.Crop != null ? Math.Min(_opt.MaxWidth, 720) : _opt.MaxWidth);
                var jpg = JpegEncoder.EncodeBgra(small.Bgra, small.Width, small.Height, small.Stride, _opt.Quality);
                var path = Path.Combine(SessionDir, job.File);
                await File.WriteAllBytesAsync(path, jpg).ConfigureAwait(false);
                _audit?.Write("screenshot",
                    ("shot", job.File), ("kind", job.Kind), ("label", job.Label), ("captured", job.At.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz")),
                    ("width", small.Width), ("height", small.Height), ("sha256", Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(jpg)).ToLowerInvariant()),
                    ("dir", SessionDir));
                Saved?.Invoke(job.File, job.Kind);
            }
            catch (Exception ex)
            {
                _audit?.Write("screenshot_failed", ("shot", job.File), ("error", ex.Message));
            }
            Interlocked.Increment(ref _done);
        }
    }

    /// <summary>Waits until every queued picture is written (tests, shutdown, before a report).</summary>
    public async Task FlushAsync(TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var expected = Volatile.Read(ref _seq) - Volatile.Read(ref _dropped);
        while (DateTime.UtcNow < until && Volatile.Read(ref _done) < expected) await Task.Delay(15).ConfigureAwait(false);
    }

    /// <summary>A file name of this session's folder, or null if the name is not one of ours (no paths).</summary>
    public string? PathOf(string name)
    {
        if (name.Length > 80 || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^\d{4}_\d{6}-\d{3}_[A-Za-z0-9-]+\.jpg$")) return null;
        var p = Path.Combine(SessionDir, name);
        return File.Exists(p) ? p : null;
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false); } catch (TimeoutException) { }
    }
}

public static class Imaging
{
    /// <summary>Outlines a rectangle (frame pixels) in red, clipped to the frame.</summary>
    public static void StrokeRect(CapturedFrame f, double x, double y, double w, double h, int thickness)
    {
        int x0 = (int)Math.Floor(x) - thickness, y0 = (int)Math.Floor(y) - thickness;
        int x1 = (int)Math.Ceiling(x + w) + thickness, y1 = (int)Math.Ceiling(y + h) + thickness;
        void Px(int px, int py)
        {
            if (px < 0 || py < 0 || px >= f.Width || py >= f.Height) return;
            int o = py * f.Stride + px * 4;
            f.Bgra[o] = 0x30; f.Bgra[o + 1] = 0x30; f.Bgra[o + 2] = 0xFF;
        }
        for (int t = 0; t < thickness; t++)
        {
            for (int px = x0; px <= x1; px++) { Px(px, y0 + t); Px(px, y1 - t); }
            for (int py = y0; py <= y1; py++) { Px(x0 + t, py); Px(x1 - t, py); }
        }
    }

    /// <summary>Box-filter downscale to at most <paramref name="maxWidth"/> wide (aspect kept); the frame itself if it fits.</summary>
    /// <summary>The part of a frame inside a rectangle (frame coordinates), clipped to the frame.</summary>
    public static CapturedFrame Crop(CapturedFrame f, double x, double y, double w, double h)
    {
        int x0 = Math.Clamp((int)Math.Floor(x), 0, Math.Max(0, f.Width - 1)), y0 = Math.Clamp((int)Math.Floor(y), 0, Math.Max(0, f.Height - 1));
        int x1 = Math.Clamp((int)Math.Ceiling(x + w), x0 + 1, f.Width), y1 = Math.Clamp((int)Math.Ceiling(y + h), y0 + 1, f.Height);
        int cw = x1 - x0, ch = y1 - y0;
        var dst = new byte[cw * ch * 4];
        for (int r = 0; r < ch; r++) Buffer.BlockCopy(f.Bgra, (y0 + r) * f.Stride + x0 * 4, dst, r * cw * 4, cw * 4);
        return new CapturedFrame(dst, cw, ch, cw * 4, f.OriginX + x0, f.OriginY + y0);
    }

    /// <summary>A rectangle grown by a margin on every side (a close-up with some context around the target).</summary>
    public static double[] Around(double[] r, double mx, double my) => new[] { r[0] - mx, r[1] - my, r[2] + 2 * mx, r[3] + 2 * my };

    public static CapturedFrame FitWidth(CapturedFrame f, int maxWidth)
    {
        if (maxWidth <= 0 || f.Width <= maxWidth) return f;
        int w = maxWidth, h = Math.Max(1, (int)Math.Round(f.Height * (double)maxWidth / f.Width));
        var dst = new byte[w * h * 4];
        double sx = (double)f.Width / w, sy = (double)f.Height / h;
        for (int y = 0; y < h; y++)
        {
            int ya = (int)(y * sy), yb = Math.Max(ya + 1, Math.Min(f.Height, (int)((y + 1) * sy)));
            for (int x = 0; x < w; x++)
            {
                int xa = (int)(x * sx), xb = Math.Max(xa + 1, Math.Min(f.Width, (int)((x + 1) * sx)));
                int b = 0, g = 0, r = 0, n = 0;
                for (int yy = ya; yy < yb; yy++)
                {
                    int row = yy * f.Stride;
                    for (int xx = xa; xx < xb; xx++)
                    {
                        int o = row + xx * 4;
                        b += f.Bgra[o]; g += f.Bgra[o + 1]; r += f.Bgra[o + 2]; n++;
                    }
                }
                int d = (y * w + x) * 4;
                dst[d] = (byte)(b / n); dst[d + 1] = (byte)(g / n); dst[d + 2] = (byte)(r / n); dst[d + 3] = 255;
            }
        }
        return new CapturedFrame(dst, w, h, w * 4, f.OriginX, f.OriginY);
    }

    /// <summary>Fills a rectangle (frame pixels) with a flat colour, e.g. to blank the console's own window.</summary>
    public static void Fill(CapturedFrame f, double x, double y, double w, double h, byte b, byte g, byte r)
    {
        int x0 = Math.Max(0, (int)x), y0 = Math.Max(0, (int)y);
        int x1 = Math.Min(f.Width, (int)Math.Ceiling(x + w)), y1 = Math.Min(f.Height, (int)Math.Ceiling(y + h));
        for (int py = y0; py < y1; py++)
            for (int px = x0; px < x1; px++)
            {
                int o = py * f.Stride + px * 4;
                f.Bgra[o] = b; f.Bgra[o + 1] = g; f.Bgra[o + 2] = r;
            }
    }
}

/// <summary>Builds the timeline of one session from its audit records: every step in order with its time, what
/// happened and its screenshot. Used for the HUD's timeline view and the <c>timeline.html</c> kept next to the
/// pictures for auditors.</summary>
public static class TimelineReport
{
    private static readonly Dictionary<string, string> TypeKo = new()
    {
        ["command"] = "명령", ["observation"] = "화면 관측", ["action"] = "동작", ["action_dropped"] = "실행 안 함",
        ["confirm_request"] = "승인 요청", ["confirm_answer"] = "승인 응답", ["confirm_withdrawn"] = "승인 취소",
        ["supervised_answer"] = "감독 승인", ["goal_end"] = "결과", ["stop"] = "정지", ["takeover"] = "사용자 개입",
        ["refused_observation"] = "차단", ["agent_error"] = "오류", ["reset"] = "새 대화", ["open_console"] = "콘솔 열기",
        ["agent_start"] = "에이전트 시작", ["console_start"] = "콘솔 시작", ["watchdog"] = "워치독 정지",
        ["policy_denied"] = "정책 거부", ["queue"] = "큐", ["approval"] = "승인 기록", ["mode"] = "모드",
        ["change_ticket"] = "변경요청 번호", ["plan_request"] = "계획 요청", ["plan"] = "변경 계획", ["plan_approved"] = "계획 승인",
        ["plan_rejected"] = "계획 반려", ["plan_executed"] = "계획 실행 결과", ["evidence"] = "증적 패키지",
    };

    public static string Label(string type) => TypeKo.GetValueOrDefault(type, type);

    public sealed record Entry(DateTimeOffset At, long Seq, string Type, string Text, string? Shot, string? ShotSha, bool? Ok)
    {
        /// <summary>The full audit record (fields the summary text leaves out).</summary>
        public JsonElement Raw { get; init; }
        public string? Field(string name) => Raw.ValueKind == JsonValueKind.Object && Raw.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(), JsonValueKind.True => "true", JsonValueKind.False => "false",
                JsonValueKind.Null or JsonValueKind.Undefined => null, _ => v.GetRawText(),
            } : null;
    }

    /// <summary>The session's records in order, with each step's screenshot and the screenshot's recorded hash.</summary>
    public static List<Entry> Read(string auditFile, string session) => Read(AuditLog.ReadLinesShared(auditFile), session);

    /// <summary>The session's records from every day file of the audit folder (a session may run past midnight).</summary>
    public static List<Entry> ReadSession(string auditDir, string session) => Read(Evidence.SessionLines(auditDir, session), session);

    public static List<Entry> Read(IEnumerable<string> lines, string session)
    {
        var hashes = new Dictionary<string, string>();
        var rows = new List<(JsonElement E, DateTimeOffset At, long Seq)>();
        foreach (var line in lines)
        {
            if (line.Length == 0) continue;
            JsonElement e;
            try { e = JsonDocument.Parse(line).RootElement.Clone(); } catch (JsonException) { continue; }
            if (!e.TryGetProperty("session", out var s) || s.GetString() != session) continue;
            var type = e.GetProperty("type").GetString() ?? "";
            if (type == "screenshot")
            {
                hashes[e.GetProperty("shot").GetString()!] = e.GetProperty("sha256").GetString()!;
                continue;
            }
            rows.Add((e, DateTimeOffset.Parse(e.GetProperty("ts").GetString()!), e.GetProperty("seq").GetInt64()));
        }
        string? Str(JsonElement e, string k) => e.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return rows.Select(r =>
        {
            var e = r.E;
            var type = Str(e, "type") ?? "";
            var shot = Str(e, "shot");
            bool? ok = e.TryGetProperty("ok", out var okv) && okv.ValueKind is JsonValueKind.True or JsonValueKind.False ? okv.GetBoolean()
                : e.TryGetProperty("approved", out var ap) && ap.ValueKind is JsonValueKind.True or JsonValueKind.False ? ap.GetBoolean() : null;
            var text = type switch
            {
                "command" => Str(e, "text"),
                "observation" => $"{Str(e, "app")} {Str(e, "url")} · 요소 {(e.TryGetProperty("elements", out var n) ? n.ToString() : "?")}{(Str(e, "note") is { } note ? " · " + note : "")}",
                "action" => $"{Str(e, "action")} {Str(e, "target")}{(Str(e, "error") is { } err ? " — " + err : "")}",
                "action_dropped" => $"{Str(e, "action")} — {Str(e, "reason")}",
                "confirm_request" => $"{Str(e, "action")} {Str(e, "target")} — {Str(e, "reason")}",
                "confirm_answer" or "supervised_answer" => ok == true ? "승인" : "거부",
                "goal_end" => Str(e, "summary"),
                "refused_observation" => $"{Str(e, "app")} {Str(e, "url")} — {Str(e, "note")}",
                "agent_error" => Str(e, "message"),
                "open_console" => $"{Str(e, "name")} {Str(e, "url")}",
                "takeover" => Str(e, "kind"),
                "watchdog" or "policy_denied" => $"{Str(e, "action")} {Str(e, "reason")}",
                "queue" => Str(e, "action") switch { "add" => "대기열에 추가: " + Str(e, "reason"), "clear" => "대기열 비움", var a => a },
                "approval" => (ok == true ? "승인" : "거부") + (Str(e, "reason") is { } why ? " · 사유: " + why : "") + (Str(e, "approver2") is { } a2 ? " · 2차 승인: " + a2 : ""),
                "mode" => e.TryGetProperty("readOnly", out var ro) && ro.ValueKind == JsonValueKind.True ? "읽기 전용 켬" : "읽기 전용 끔",
                "change_ticket" => Str(e, "ticket") is { } tk ? tk : "해제",
                "plan_request" => Str(e, "goal"),
                "plan" => $"{Str(e, "planId")} · {Str(e, "steps") ?? (e.TryGetProperty("steps", out var st) ? st.ToString() : "?")}단계{(Str(e, "problem") is { } pr ? " — " + pr : "")}",
                "plan_approved" => $"{Str(e, "planId")} · {Str(e, "ticket")}{(Str(e, "reason") is { } rs ? " · 사유: " + rs : "")}",
                "plan_rejected" => $"{Str(e, "planId")}{(Str(e, "note") is { } nt ? " · 수정 요청: " + nt : "")}",
                "plan_executed" => $"{Str(e, "planId")} — {Str(e, "summary")}",
                "evidence" => Str(e, "file"),
                _ => "",
            } ?? "";
            return new Entry(r.At, r.Seq, type, text.Trim(), shot, shot != null && hashes.TryGetValue(shot, out var hh) ? hh : null, ok) { Raw = e };
        }).OrderBy(x => x.Seq).ToList();
    }

    /// <summary>A self-contained HTML page; <paramref name="imageUrl"/> maps a shot file name to its link.</summary>
    public static string Html(IReadOnlyList<Entry> entries, string session, Func<string, string> imageUrl, string? title = null)
    {
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"ko\"><head><meta charset=\"utf-8\"><title>")
          .Append(E(title ?? $"Skydive VCF 타임라인 {session}"))
          .Append("</title><style>")
          .Append("body{font-family:'Segoe UI','Malgun Gothic',sans-serif;background:#0c141c;color:#e3ebf2;margin:0;padding:24px}")
          .Append("h1{font-size:18px;margin:0 0 4px}.sub{color:#8ba0b3;font-size:12px;margin-bottom:18px}")
          .Append(".e{display:grid;grid-template-columns:92px 96px 1fr;gap:10px;padding:10px 0;border-top:1px solid #24384a;font-size:13px}")
          .Append(".t{color:#8ba0b3;font-variant-numeric:tabular-nums}.k{font-weight:600}.k.bad{color:#ff6b5e}.k.good{color:#62c96b}")
          .Append(".x{word-break:break-word}.x img{display:block;max-width:min(100%,560px);margin-top:8px;border:1px solid #24384a;border-radius:6px;cursor:zoom-in}")
          .Append(".h{color:#5d7488;font:11px Consolas,monospace;margin-top:4px}")
          .Append("</style></head><body>");
        sb.Append("<h1>").Append(E(title ?? "Skydive VCF Console — 작업 타임라인")).Append("</h1>");
        sb.Append("<div class=\"sub\">세션 ").Append(E(session)).Append(" · ").Append(entries.Count).Append("개 기록 · 스크린샷 ")
          .Append(entries.Count(x => x.Shot != null)).Append("장 · 해시는 감사 로그와 대조 가능</div>");
        foreach (var x in entries)
        {
            var cls = x.Ok == false || x.Type is "agent_error" or "refused_observation" or "action_dropped" or "watchdog" or "policy_denied" ? " bad" : x.Type == "goal_end" && x.Ok == true ? " good" : "";
            sb.Append("<div class=\"e\"><div class=\"t\">").Append(E(x.At.ToString("HH:mm:ss.fff"))).Append("</div>")
              .Append("<div class=\"k").Append(cls).Append("\">").Append(E(Label(x.Type))).Append("</div>")
              .Append("<div class=\"x\">").Append(E(x.Text));
            if (x.Shot != null)
            {
                var url = E(imageUrl(x.Shot));
                sb.Append("<a href=\"").Append(url).Append("\" target=\"_blank\"><img loading=\"lazy\" src=\"").Append(url).Append("\" alt=\"").Append(E(x.Shot)).Append("\"></a>")
                  .Append("<div class=\"h\">").Append(E(x.Shot)).Append(x.ShotSha != null ? " · sha256 " + E(x.ShotSha[..16]) + "…" : " · (저장 중)").Append("</div>");
            }
            sb.Append("</div></div>");
        }
        sb.Append("</body></html>");
        return sb.ToString();
    }
}
