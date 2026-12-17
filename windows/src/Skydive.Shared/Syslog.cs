using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Skydive;

/// <summary>
/// Sends every audit record to a SIEM in real time as RFC 5424 syslog (facility local0, severity info; warnings
/// for refusals and errors). <c>udp://10.1.1.10:514</c> or <c>tcp://siem.bank.local:601</c> (octet-counted frames).
/// Never blocks the console: records queue in memory (bounded) and a background sender reconnects on failure.
/// The local audit file stays the system of record; syslog is the copy users cannot touch.
/// </summary>
public sealed class SyslogForwarder : IAsyncDisposable
{
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly string _scheme, _host;
    private readonly int _port;
    private readonly string _app;
    private readonly Task _worker;
    private readonly CancellationTokenSource _cts = new();
    private long _sent, _failed;

    public long Sent => Interlocked.Read(ref _sent);
    public long Failed => Interlocked.Read(ref _failed);
    public string? LastError { get; private set; }
    public string Target => $"{_scheme}://{_host}:{_port}";

    public static bool TryParse(string url, out string scheme, out string host, out int port)
    {
        scheme = host = "";
        port = 0;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("udp" or "tcp") || string.IsNullOrEmpty(u.Host)) return false;
        scheme = u.Scheme;
        host = u.Host;
        port = u.Port > 0 ? u.Port : (u.Scheme == "udp" ? 514 : 601);
        return true;
    }

    public SyslogForwarder(string url, string app = "SkydiveVCF")
    {
        if (!TryParse(url, out _scheme, out _host, out _port)) throw new ArgumentException("syslog URL must be udp://host:port or tcp://host:port");
        _app = app;
        _worker = Task.Run(RunAsync);
    }

    /// <summary>Queues one audit JSON line.</summary>
    public void Enqueue(string json) => _queue.Writer.TryWrite(json);

    public static string Format(string json, string app, DateTimeOffset at)
    {
        bool warn = json.Contains("\"type\":\"refused") || json.Contains("\"type\":\"agent_error\"") || json.Contains("\"type\":\"error\"")
                    || json.Contains("\"type\":\"watchdog\"") || json.Contains("\"type\":\"confirm_request\"");
        int pri = 16 * 8 + (warn ? 4 : 6);
        var host = Environment.MachineName.Replace(' ', '_');
        return $"<{pri}>1 {at.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ} {host} {app} {Environment.ProcessId} audit - {json}";
    }

    private async Task RunAsync()
    {
        UdpClient? udp = null;
        TcpClient? tcp = null;
        NetworkStream? stream = null;
        try
        {
            await foreach (var json in _queue.Reader.ReadAllAsync(_cts.Token))
            {
                var bytes = Encoding.UTF8.GetBytes(Format(json, _app, DateTimeOffset.Now));
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        if (_scheme == "udp")
                        {
                            udp ??= new UdpClient();
                            await udp.SendAsync(bytes, bytes.Length, _host, _port).ConfigureAwait(false);
                        }
                        else
                        {
                            if (stream == null)
                            {
                                tcp = new TcpClient();
                                await tcp.ConnectAsync(_host, _port, _cts.Token).ConfigureAwait(false);
                                stream = tcp.GetStream();
                            }
                            var frame = Encoding.ASCII.GetBytes(bytes.Length + " ");
                            await stream.WriteAsync(frame, _cts.Token).ConfigureAwait(false);
                            await stream.WriteAsync(bytes, _cts.Token).ConfigureAwait(false);
                        }
                        Interlocked.Increment(ref _sent);
                        LastError = null;
                        break;
                    }
                    catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
                    {
                        LastError = ex.Message;
                        stream?.Dispose(); tcp?.Dispose(); stream = null; tcp = null;
                        if (attempt == 2) Interlocked.Increment(ref _failed);
                        else await Task.Delay(500 * (attempt + 1), _cts.Token).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            udp?.Dispose(); stream?.Dispose(); tcp?.Dispose();
        }
    }

    public async Task FlushAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (_queue.Reader.Count > 0 && DateTime.UtcNow < until) await Task.Delay(20).ConfigureAwait(false);
        await Task.Delay(50).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _worker.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch (TimeoutException) { _cts.Cancel(); }
    }
}

/// <summary>
/// 변경 작업 결과서 (Markdown): the record a change ticket or a shift hand-over needs — who, when, under which
/// configuration and mode, every command with its result and verification, every approval with its reason and
/// second approver (and whether Windows verified that approver), every refusal by policy, and the screenshot
/// index with hashes that can be checked against the audit trail.
/// </summary>
public static class SessionReport
{
    public static string Markdown(IReadOnlyList<TimelineReport.Entry> entries, string session, string user, string host)
    {
        var sb = new StringBuilder();
        var goals = new List<List<TimelineReport.Entry>>();
        foreach (var e in entries)
        {
            if (e.Type == "command") goals.Add(new List<TimelineReport.Entry>());
            if (goals.Count > 0) goals[^1].Add(e);
        }
        string Cell(string? s) => (s ?? "").Replace("|", "\\|").Replace("\n", " ").Trim();
        var first = entries.FirstOrDefault()?.At;
        var last = entries.LastOrDefault()?.At;
        var start = entries.FirstOrDefault(e => e.Type == "console_start");
        int ok = goals.Count(g => g.Any(e => e.Type == "goal_end" && e.Ok == true));
        var approvals = entries.Where(e => e.Type == "approval").ToList();
        var refusals = entries.Where(e => e.Type is "policy_denied" or "refused_observation" or "action_dropped" or "watchdog" or "approver_rejected").ToList();

        sb.AppendLine("# 변경 작업 결과서 — Skydive VCF Console").AppendLine();
        sb.AppendLine("## 1. 작업 개요").AppendLine();
        sb.AppendLine("| 항목 | 내용 |").AppendLine("|---|---|");
        sb.AppendLine($"| 작업자 | {Cell(user)} @ {Cell(host)} |");
        if (first != null) sb.AppendLine($"| 작업 기간 | {first:yyyy-MM-dd HH:mm:ss} ~ {last:yyyy-MM-dd HH:mm:ss} |");
        sb.AppendLine($"| 세션 | `{session}` |");
        if (start?.Field("configSha256") is { } sha) sb.AppendLine($"| 설정 파일 | {Cell(start.Field("config"))} (SHA-256 `{sha[..16]}…`) |");
        if (start?.Field("version") is { } ver) sb.AppendLine($"| 콘솔 버전 | {ver} |");
        sb.AppendLine($"| 명령 | {goals.Count}건 (완료 {ok} · 미완료 {goals.Count - ok}) |");
        sb.AppendLine($"| 동작 / 승인 / 정책 거부 | {entries.Count(e => e.Type == "action")}회 / {approvals.Count(a => a.Ok == true)}건 승인 · {approvals.Count(a => a.Ok == false)}건 거부 / {refusals.Count}건 |");
        sb.AppendLine($"| 스크린샷 | {entries.Count(e => e.Shot != null)}장 (해시 감사 로그 기록) |");
        if (entries.Any(e => e.Type == "command" && e.Field("readOnly") == "true")) sb.AppendLine("| 모드 | 읽기 전용 명령 포함 |");
        var tickets = entries.Select(e => e.Field("ticket")).Where(t => !string.IsNullOrEmpty(t)).Distinct().ToList();
        sb.AppendLine($"| 변경요청 번호 | {(tickets.Count > 0 ? string.Join(", ", tickets) : "없음")} |");

        sb.AppendLine().AppendLine("## 2. 명령별 결과").AppendLine();
        sb.AppendLine("| # | 시각 | 명령 | 결과 | 검증 | 소요 | 동작 |").AppendLine("|---|---|---|---|---|---|---|");
        for (int i = 0; i < goals.Count; i++)
        {
            var g = goals[i];
            var end = g.LastOrDefault(e => e.Type == "goal_end");
            var dur = end != null ? (end.At - g[0].At).TotalSeconds.ToString("0.0") + "s" : "-";
            var summary = end?.Text ?? "";
            var vi = summary.IndexOf("검증:", StringComparison.Ordinal);
            var verify = vi >= 0 ? summary[(vi + 3)..].Trim() : (end?.Ok == true && g.Any(e => e.Type == "approval" && e.Ok == true) ? "⚠️ 검증 기록 없음" : "-");
            var res = end == null ? "진행 중/중단" : (end.Ok == true ? "✅ " : "⚠️ ") + (vi >= 0 ? summary[..vi].Trim() : summary);
            if (g.FirstOrDefault(e => e.Type == "plan") is { } planned)
            {
                // A plan run changes nothing; its text is in 2.1, so the row only names it.
                res = planned.Field("problem") is { } prob ? "⚠️ 계획 작성 실패: " + prob : $"📋 계획 {planned.Field("planId")} 작성 ({planned.Field("steps")}단계, 2.1 참조)";
                verify = "-";
            }
            sb.AppendLine($"| {i + 1} | {g[0].At:HH:mm:ss} | {Cell(g[0].Text)} | {Cell(res)} | {Cell(verify)} | {dur} | {g.Count(e => e.Type == "action")} |");
        }

        var plans = entries.Where(e => e.Type == "plan").ToList();
        if (plans.Count > 0)
        {
            sb.AppendLine().AppendLine("## 2.1 변경 계획").AppendLine();
            sb.AppendLine("| 계획 | 작성 | 작업 | 단계 | 결정 | 실행 결과 | 계획 SHA-256 |").AppendLine("|---|---|---|---|---|---|---|");
            foreach (var p in plans)
            {
                var id = p.Field("planId");
                var ap = entries.LastOrDefault(e => e.Type == "plan_approved" && e.Field("planId") == id);
                var rj = entries.LastOrDefault(e => e.Type == "plan_rejected" && e.Field("planId") == id);
                var ex = entries.LastOrDefault(e => e.Type == "plan_executed" && e.Field("planId") == id);
                var decision = p.Field("problem") is { } prob ? "작성 실패: " + prob
                    : ap != null ? $"승인 {ap.At:HH:mm:ss}{(ap.Field("reason") is { } why ? " · " + why : "")}"
                    : rj != null ? "반려" + (rj.Field("note") is { } note ? " · " + note : "") : "결정 없음";
                var result = ex == null ? "-" : (ex.Field("ok") == "true" ? "✅ " : "⚠️ ") + ex.Field("summary");
                sb.AppendLine($"| {id} | {p.At:HH:mm:ss} | {Cell(p.Field("goal"))} | {p.Field("steps")} | {Cell(decision)} | {Cell(result)} | `{p.Field("planSha256")?[..16]}…` |");
            }
            foreach (var p in plans.Where(p => entries.Any(e => e.Type == "plan_approved" && e.Field("planId") == p.Field("planId"))))
            {
                sb.AppendLine().AppendLine($"**승인된 계획 {p.Field("planId")}**").AppendLine();
                foreach (var line in (p.Field("text") ?? "").Split('\n')) sb.AppendLine("> " + line.TrimEnd());
            }
        }

        sb.AppendLine().AppendLine("## 3. 승인 내역").AppendLine();
        if (approvals.Count == 0) sb.AppendLine("승인 요청 없음.");
        else
        {
            sb.AppendLine("| 시각 | 동작 | 결정 | 사유 | 2차 승인자 | Windows 인증 | 화면 |").AppendLine("|---|---|---|---|---|---|---|");
            foreach (var a in approvals)
            {
                var req = entries.LastOrDefault(e => e.Type == "confirm_request" && e.Field("id") == a.Field("id"));
                var verified = a.Field("approver2Verified") == "true" ? "✅ 인증됨" : string.IsNullOrEmpty(a.Field("approver2")) ? "-" : "ID 기록만";
                sb.AppendLine($"| {a.At:HH:mm:ss} | {Cell(req?.Text ?? a.Field("id"))} | {(a.Ok == true ? "승인" : "거부")} | {Cell(a.Field("reason"))} | {Cell(a.Field("approver2"))} | {verified} | {(req?.Shot != null ? $"`{req.Shot}`" : "-")} |");
            }
        }

        sb.AppendLine().AppendLine("## 4. 정책 거부·차단").AppendLine();
        if (refusals.Count == 0) sb.AppendLine("없음.");
        foreach (var r in refusals) sb.AppendLine($"- `{r.At:HH:mm:ss}` **{TimelineReport.Label(r.Type)}** {Cell(r.Text)}");

        for (int i = 0; i < goals.Count; i++)
        {
            sb.AppendLine().AppendLine($"## 5.{i + 1} 상세 — {Cell(goals[i][0].Text)}").AppendLine();
            foreach (var e in goals[i])
            {
                if (e.Type is "observation") continue; // pictures carry it
                var shot = e.Shot != null ? $" — 📷 `{e.Shot}`" : "";
                sb.AppendLine($"- `{e.At:HH:mm:ss.fff}` **{TimelineReport.Label(e.Type)}** {Cell(e.Text)}{shot}");
            }
        }

        var shots = entries.Where(e => e.Shot != null).ToList();
        if (shots.Count > 0)
        {
            sb.AppendLine().AppendLine("## 6. 스크린샷 색인").AppendLine();
            sb.AppendLine("| 파일 | 단계 | SHA-256 (앞 16자) |").AppendLine("|---|---|---|");
            foreach (var e in shots) sb.AppendLine($"| `{e.Shot}` | {TimelineReport.Label(e.Type)} | `{(e.ShotSha is { Length: >= 16 } h ? h[..16] : "저장 중")}` |");
        }
        sb.AppendLine().AppendLine("> 무결성 확인: `SkydiveVcf.exe --verify-audit <감사 폴더>` (일자 간 체인과 모든 스크린샷 해시를 검사).");
        return sb.ToString();
    }
}
