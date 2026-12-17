using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Skydive.Policy;

namespace Skydive.Console;

/// <summary>
/// Jobs from another agent (Claude Code over MCP; the skydive-tandem model: the coding agent is the brain, this
/// console is the hands). A job is one small UI task with an id, a state and a verifiable result:
/// <c>queued → running → (awaiting_approval | plan_ready) → completed | failed | rejected | cancelled | timeout</c>.
///
/// Rules: jobs run one at a time and only while the operator is not using the console; inspection jobs are
/// read-only by force; change jobs exist only when <c>integrations.claudeCode.allowChanges</c>; plans are written
/// read-only and wait for a person to approve them in the HUD. No call lets an agent approve anything.
/// </summary>
public sealed class JobManager : IDisposable
{
    public const string Source = "claude-code";

    public sealed class Job
    {
        public required string Id { get; init; }
        public required string Task { get; init; }
        public required string Kind { get; init; }          // inspect | change | plan
        public string? ExpectedText { get; init; }
        public int TimeoutSec { get; init; }
        public bool Screenshot { get; init; }
        public string Client { get; init; } = "claude-code";
        public string State { get; set; } = "queued";
        public DateTimeOffset Created { get; init; } = DateTimeOffset.Now;
        public DateTimeOffset? Started { get; set; }
        public DateTimeOffset? Ended { get; set; }
        public string? Summary { get; set; }
        public bool? Verified { get; set; }
        public string? Evidence { get; set; }
        public string? Shot { get; set; }
        public string? PlanId { get; set; }
        public string? PlanText { get; set; }
        public string? Error { get; set; }
        public int Approvals { get; set; }
        public readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Finished => State is "completed" or "failed" or "rejected" or "cancelled" or "timeout";
    }

    private readonly ConsoleHost _host;
    private readonly ConsoleConfig.ClaudeCodeSection _cfg;
    private readonly AuditLog? _audit;
    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly ConcurrentQueue<string> _pending = new();
    private readonly object _lock = new();
    private readonly Timer _tick;
    private readonly Action _unsubscribe;
    private readonly CancellationTokenSource _stop = new();
    private Job? _current;
    private long _seq;
    private DateTimeOffset _closedAt;
    public DateTimeOffset? LastClientCall { get; private set; }

    public JobManager(ConsoleHost host, ConsoleConfig cfg, AuditLog? audit)
    {
        _host = host;
        _cfg = cfg.Integrations.ClaudeCode;
        _audit = audit;
        var (reader, unsubscribe) = host.Subscribe();
        _unsubscribe = unsubscribe;
        _ = Task.Run(() => PumpAsync(reader));
        _tick = new Timer(_ => Tick(), null, 300, 300);
    }

    public bool Enabled => _cfg.Enabled;
    public Job? Current => _current;
    public IEnumerable<Job> Recent => _jobs.Values.OrderByDescending(j => j.Created).Take(30);
    public void Touch() => LastClientCall = DateTimeOffset.Now;

    public (Job? Job, string? Error) Create(string task, string kind, string? expectedText, int timeoutSec, bool screenshot, string? client = null)
    {
        Touch();
        task = (task ?? "").Trim();
        kind = string.IsNullOrEmpty(kind) ? "inspect" : kind;
        if (!_cfg.Enabled) return (null, "Claude Code 연동이 꺼져 있습니다 (integrations.claudeCode.enabled)");
        if (task.Length == 0) return (null, "task가 비어 있습니다");
        if (task.Length > 2000) return (null, "task가 너무 깁니다 (2000자 이하, 한 번에 작은 단계 하나)");
        if (kind is not ("inspect" or "change" or "plan")) return (null, "kind는 inspect, change, plan 중 하나입니다");
        if (kind == "change" && !_cfg.AllowChanges)
            return (null, "이 콘솔은 Claude Code의 직접 변경을 허용하지 않습니다 (integrations.claudeCode.allowChanges=false). kind=\"plan\"으로 계획을 요청하면 운영자가 HUD에서 승인합니다.");
        if (kind == "plan" && !_cfg.AllowPlans) return (null, "변경 계획 요청이 허용되지 않습니다 (integrations.claudeCode.allowPlans=false)");
        // Secrets never go into a task (they would sit in the audit log and the model's context).
        if (_host.Redact(task) != task) return (null, "비밀번호·토큰·키 같은 비밀 값은 작업에 넣을 수 없습니다. 로그인은 운영자가 직접 합니다.");
        if (_pending.Count >= 10) return (null, "대기 중인 작업이 너무 많습니다 (10건)");
        var max = Math.Max(30, _cfg.MaxJobSec);
        var job = new Job
        {
            Id = $"j{DateTime.Now:MMdd}-{Interlocked.Increment(ref _seq):000}",
            Task = task, Kind = kind, ExpectedText = string.IsNullOrWhiteSpace(expectedText) ? null : expectedText.Trim(),
            TimeoutSec = Math.Clamp(timeoutSec <= 0 ? (kind == "plan" ? max : 300) : timeoutSec, 10, max),
            Screenshot = screenshot && _cfg.Screenshots, Client = client ?? Source,
        };
        _jobs[job.Id] = job;
        _pending.Enqueue(job.Id);
        _audit?.Write("job", ("jobId", job.Id), ("kind", kind), ("task", task), ("expected", job.ExpectedText), ("client", job.Client), ("state", "queued"));
        Publish(job);
        return (job, null);
    }

    public Job? Get(string id) { Touch(); return _jobs.TryGetValue(id, out var j) ? j : null; }

    public async Task<Job?> WaitAsync(string id, int seconds)
    {
        if (Get(id) is not { } j) return null;
        if (!j.Finished && seconds > 0) await Task.WhenAny(j.Done.Task, Task.Delay(TimeSpan.FromSeconds(Math.Min(seconds, 55)))).ConfigureAwait(false);
        return j;
    }

    public string? Cancel(string id)
    {
        Touch();
        if (!_jobs.TryGetValue(id, out var j)) return "없는 작업입니다";
        if (j.Finished) return null;
        if (_current == j) _host.Stop("stop");
        Finish(j, "cancelled", "Claude Code가 취소했습니다");
        return null;
    }

    // ------------------------------------------------------------------ running

    private void Tick()
    {
        try
        {
            lock (_lock)
            {
                if (_current is { } c)
                {
                    // A plan closed without a revision request was rejected by the operator.
                    if (c.State == "plan_closed" && DateTimeOffset.Now - _closedAt > TimeSpan.FromSeconds(1.5))
                        Finish(c, "rejected", "운영자가 계획을 반려했습니다");
                    var started = c.Started ?? c.Created;
                    if (!c.Finished && DateTimeOffset.Now - started > TimeSpan.FromSeconds(c.TimeoutSec))
                    {
                        _host.Stop("stop");
                        Finish(c, "timeout", $"{c.TimeoutSec}초 안에 끝나지 않아 멈췄습니다");
                    }
                    if (c.Finished) _current = null;
                    else return;
                }
                if (!_host.IsIdle || _host.AgentState is not ("idle" or "paused")) return;
                while (_pending.TryDequeue(out var id))
                {
                    if (!_jobs.TryGetValue(id, out var j) || j.Finished) continue;
                    Start(j);
                    return;
                }
            }
        }
        catch (Exception) { /* the timer must keep running */ }
    }

    private void Start(Job j)
    {
        j.Started = DateTimeOffset.Now;
        j.State = "running";
        _current = j;
        var tagged = $"[Claude Code 작업 {j.Id}] {j.Task}";
        var err = j.Kind switch
        {
            "plan" => _host.RequestPlanFrom(Source, j.Task),
            "change" => _host.SayFrom(Source, tagged, readOnly: false),
            _ => _host.SayFrom(Source, tagged, readOnly: true),
        };
        _audit?.Write("job", ("jobId", j.Id), ("state", "running"), ("error", err));
        if (err != null) Finish(j, "failed", err);
        else Publish(j);
    }

    private async Task PumpAsync(System.Threading.Channels.ChannelReader<string> reader)
    {
        try
        {
            await foreach (var line in reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                var j = _current;
                if (j == null || j.Finished) continue;
                JsonObject o;
                try { o = JsonNode.Parse(line)!.AsObject(); } catch (Exception) { continue; }
                var type = o["type"]?.GetValue<string>();
                switch (type)
                {
                    case "confirm" when o["mode"]?.GetValue<string>() == "gate":
                        j.State = "awaiting_approval";
                        j.Approvals++;
                        Publish(j);
                        break;
                    case "confirm_closed" when j.State == "awaiting_approval":
                        j.State = "running";
                        Publish(j);
                        break;
                    case "login":
                        // The console session expired: the goal was paused, the job waits for the operator to sign in.
                        if (o["state"]?.GetValue<string>() == "required") { j.State = "awaiting_login"; Publish(j); }
                        else if (j.State == "awaiting_login") { j.State = "running"; Publish(j); }
                        break;
                    case "plan":
                        var st = o["state"]?.GetValue<string>();
                        if (st == "ready")
                        {
                            j.State = "plan_ready";
                            j.PlanId = o["id"]?.GetValue<string>();
                            j.PlanText = o["text"]?.GetValue<string>();
                            Publish(j);
                        }
                        else if (st == "failed") Finish(j, "failed", o["problem"]?.GetValue<string>() ?? "계획 작성 실패", planText: o["text"]?.GetValue<string>());
                        else if (st == "running") { j.State = "running"; Publish(j); }
                        else if (st == "closed") { j.State = "plan_closed"; _closedAt = DateTimeOffset.Now; }
                        else if (st == "writing" && j.State == "plan_closed") { j.State = "running"; j.PlanId = null; Publish(j); } // asked for a revision
                        else if (st == "done")
                            await FinishWithVerifyAsync(j, o["ok"]?.GetValue<bool>() == true, j.Summary ?? "계획을 실행했습니다", null).ConfigureAwait(false);
                        break;
                    case "finished" when j.State == "awaiting_login":
                        break; // the paused goal; the job goes on after sign-in
                    case "finished":
                        var ok = o["ok"]?.GetValue<bool>() == true;
                        var summary = o["summary"]?.GetValue<string>() ?? "";
                        j.Summary = summary;
                        if (j.Kind == "plan" && j.State is "running" && j.PlanId == null) break; // the plan event follows
                        if (j.Kind == "plan" && j.State == "plan_ready") break;                   // waiting for the HUD
                        if (j.Kind == "plan" && j.PlanId != null && j.State == "running") { j.Shot = o["shot"]?.GetValue<string>(); break; } // plan_executed follows
                        await FinishWithVerifyAsync(j, ok, summary, o["shot"]?.GetValue<string>()).ConfigureAwait(false);
                        break;
                    case "status" when o["state"]?.GetValue<string>() == "exited":
                        Finish(j, "failed", "에이전트가 종료되었습니다");
                        break;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task FinishWithVerifyAsync(Job j, bool ok, string summary, string? shot)
    {
        j.Summary = summary;
        j.Shot = shot ?? j.Shot;
        if (j.ExpectedText is { } want && ok)
        {
            // Look at the screen itself, not at what the agent says: retry briefly while the page settles.
            for (int i = 0; i < 4 && j.Verified != true; i++)
            {
                try
                {
                    var obs = await _host.ObserveNowAsync().ConfigureAwait(false);
                    var hit = obs.Ui.FirstOrDefault(e => e.Label.Contains(want, StringComparison.OrdinalIgnoreCase) || (e.Value?.Contains(want, StringComparison.OrdinalIgnoreCase) ?? false));
                    j.Verified = hit != null;
                    j.Evidence = hit != null ? $"{hit.Role} \"{ElementBudget.Truncate(_host.Redact(hit.Label), 120)}\"" : $"화면에서 \"{want}\"를 찾지 못했습니다";
                }
                catch (Exception ex) { j.Evidence = "확인 실패: " + ex.Message; }
                if (j.Verified != true) await Task.Delay(500).ConfigureAwait(false);
            }
        }
        var refused = summary.StartsWith("실패", StringComparison.Ordinal);
        Finish(j, ok && !refused ? "completed" : "failed", ok ? null : summary);
    }

    private void Finish(Job j, string state, string? error, string? planText = null)
    {
        if (j.Finished) return;
        j.State = state;
        j.Error = error;
        if (planText != null) j.PlanText = planText;
        j.Ended = DateTimeOffset.Now;
        _audit?.Write("job", ("jobId", j.Id), ("state", state), ("verified", j.Verified), ("error", error), ("summary", j.Summary), ("planId", j.PlanId));
        Publish(j);
        j.Done.TrySetResult();
    }

    private void Publish(Job j) => _host.Publish("job", new JsonObject
    {
        ["id"] = j.Id, ["state"] = j.State, ["kind"] = j.Kind, ["task"] = j.Task, ["client"] = j.Client,
    });

    /// <summary>The job as the calling agent sees it, with a hint for its next move (tandem's "next").</summary>
    public JsonObject Describe(Job j)
    {
        var o = new JsonObject
        {
            ["job_id"] = j.Id, ["state"] = j.State, ["kind"] = j.Kind, ["task"] = j.Task,
            ["summary"] = j.Summary is { } s ? _host.Redact(s) : null,
            ["verified"] = j.ExpectedText == null ? null : j.Verified ?? false,
            ["evidence"] = j.Evidence, ["error"] = j.Error, ["plan_id"] = j.PlanId,
            ["plan"] = j.PlanText is { } p ? _host.Redact(p) : null,
            ["approvals_asked"] = j.Approvals,
            ["elapsed_sec"] = Math.Round(((j.Ended ?? DateTimeOffset.Now) - (j.Started ?? j.Created)).TotalSeconds, 1),
            ["next"] = Next(j),
        };
        return o;
    }

    private static string Next(Job j) => j.State switch
    {
        "queued" => "콘솔이 다른 작업 중이거나 운영자가 사용 중입니다. skydive_result로 계속 기다리세요.",
        "running" => "실행 중입니다. skydive_result(job_id)로 계속 기다리세요.",
        "awaiting_approval" => "되돌릴 수 없을 수 있는 동작이라 운영자가 HUD에서 승인할 때까지 기다립니다. 직접 승인할 방법은 없습니다. 운영자에게 HUD를 확인해 달라고 하세요.",
        "awaiting_login" => "콘솔 세션이 만료되어 로그인 화면이 떴습니다. 운영자가 직접 로그인하고 HUD에서 '이어서 계속'을 누르면 같은 작업이 이어집니다. 사용자에게 알리고 skydive_result로 기다리세요. 비밀번호는 절대 다루지 마세요.",
        "plan_closed" => "운영자가 계획을 닫았습니다. 수정 요청이면 새 계획이 곧 작성됩니다.",
        "plan_ready" => "변경 계획이 작성되어 운영자의 HUD 승인을 기다립니다. 계획(plan)을 사용자에게 보여 주고, 승인되면 같은 job이 실행을 이어 갑니다.",
        "completed" when j.Verified == false => "완료로 끝났지만 expected_text가 화면에 없습니다. skydive_observe로 화면을 확인한 뒤 판단하세요. 그냥 다시 실행하지 마세요.",
        "completed" => "끝났습니다. 결과를 확인하고 다음 작은 단계로 넘어가세요.",
        "rejected" => "운영자가 거부했습니다. 같은 작업을 다시 보내지 말고 사용자에게 이유를 물으세요.",
        "timeout" => "시간 안에 끝나지 않아 멈췄습니다. skydive_observe로 화면을 확인한 뒤 더 작은 단계로 나눠 보내세요.",
        "cancelled" => "취소되었습니다.",
        _ => "실패했습니다. error와 summary를 읽고, skydive_observe로 화면을 본 뒤 방법을 바꾸세요.",
    };

    public void Dispose()
    {
        _tick.Dispose();
        _stop.Cancel();
        _unsubscribe();
    }
}
