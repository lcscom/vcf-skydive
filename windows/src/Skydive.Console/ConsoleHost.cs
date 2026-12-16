using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Skydive.Policy;

namespace Skydive.Console;

/// <summary>Records the latest observation (to name action targets in the HUD and the audit trail) and, in
/// supervised mode, holds every action until the operator approves it.</summary>
public sealed class TrackingDesktop : IDesktop
{
    private readonly IDesktop _inner;
    private Dictionary<string, Element> _last = new();

    public Func<AgentAction, Element?, CancellationToken, Task<bool>>? Supervise { get; set; }
    public Observation? LastObservation { get; private set; }
    public ShotRecorder? Recorder { get; set; }
    public bool ShotBeforeEachAction { get; set; } = true;
    /// <summary>Screenshot of the latest observation / of the screen just before the latest action.</summary>
    public string? LastObserveShot { get; private set; }
    public string? LastActionShot { get; private set; }
    /// <summary>Host rules checked before every action (read-only mode, watchdog); a reason refuses it.</summary>
    public Func<AgentAction, Element?, string?>? Policy { get; set; }
    /// <summary>The element of the latest click: the field a following "type" goes into.</summary>
    public Element? LastClicked { get; private set; }
    /// <summary>Screen rectangles to black out in screenshots: password fields of the latest observation.</summary>
    public IReadOnlyList<double[]> Masks { get; private set; } = Array.Empty<double[]>();

    public TrackingDesktop(IDesktop inner) => _inner = inner;

    public Element? Lookup(string? id) => id != null && _last.TryGetValue(id, out var e) ? e : null;

    public async Task<Observation> ObserveAsync(CancellationToken ct = default)
    {
        var o = await _inner.ObserveAsync(ct).ConfigureAwait(false);
        LastObservation = o;
        _last = o.Ui.GroupBy(e => e.Id).ToDictionary(g => g.Key, g => g.First());
        Masks = o.Ui.Where(e => e.Role == "passwordfield" && e.Frame is { Length: 4 }).Select(e => e.Frame!).ToList();
        LastObserveShot = Recorder?.Shot("observe", o.App, null, Masks);
        return o;
    }

    public async Task<ActionOutcome> PerformAsync(AgentAction action, CancellationToken ct = default)
    {
        LastActionShot = null;
        var target = action.Kind == "type" ? LastClicked : Lookup(action.Target);
        if (Recorder != null && ShotBeforeEachAction && action.Kind is not ("wait" or "done" or "ask"))
            LastActionShot = Recorder.Shot("action", action.Describe(), Lookup(action.Target)?.Frame, Masks);
        if (Policy?.Invoke(action, target) is { } refusal) return ActionOutcome.Failure(refusal);
        if (action.Kind == "click") LastClicked = Lookup(action.Target);
        if (Supervise != null && !await Supervise(action, Lookup(action.Target), ct).ConfigureAwait(false))
            return ActionOutcome.Failure("the operator did not approve this action (supervised mode)");
        return await _inner.PerformAsync(action, ct).ConfigureAwait(false);
    }

    public Task<ulong> WaitForSettleAsync(ulong maxMs, CancellationToken ct = default) => _inner.WaitForSettleAsync(maxMs, ct);
}

/// <summary>
/// Owns the agent process, the live session, the audit trail and the HUD's event stream. All HUD requests go
/// through here; nothing in the HUD can act on the desktop except by speaking to the agent.
/// </summary>
public sealed class ConsoleHost : IAsyncDisposable
{
    public sealed record PendingConfirm(string Id, string Kind, JsonObject Payload, TaskCompletionSource<bool> Tcs, string? FourEyes);

    private readonly ConsoleConfig _cfg;
    private readonly string _baseDir;
    private readonly TrackingDesktop _desktop;
    private readonly AuditLog? _audit;
    private readonly Func<string?> _readKey;
    private readonly string _agentPath;
    private readonly Action<string> _log;
    private readonly object _lock = new();
    private readonly List<Channel<string>> _subscribers = new();
    private readonly LinkedList<string> _history = new();
    private readonly ConcurrentDictionary<string, PendingConfirm> _pending = new();
    private AgentBridge? _bridge;
    private LiveSession? _session;
    private int _supervisedSeq;
    private readonly List<DateTime> _restarts = new();
    private volatile bool _stopping;

    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public string AgentState { get; private set; } = "stopped";
    public int? AgentPid => _bridge is { IsRunning: true } b ? b.ProcessId : null;
    public string? Model { get; private set; }
    public bool KeyPresent { get; private set; }
    public Action<bool>? OnActing { get; set; }
    /// <summary>Called when a confirmation needs the operator's eyes (bring the HUD to the front).</summary>
    public Action? OnAttention { get; set; }
    public Func<string?, (string? App, string? Url)>? TargetInfo { get; set; }
    public ConsoleConfig Config => _cfg;
    public ShotRecorder? Recorder
    {
        get => _desktop.Recorder;
        set { _desktop.Recorder = value; _desktop.ShotBeforeEachAction = _cfg.Recording.BeforeEachAction; }
    }
    private string? Shot(string kind, string label = "", double[]? highlight = null) => _desktop.Recorder?.Shot(kind, label, highlight, _desktop.Masks);

    // ------------------------------------------------------------------ operating rules
    private readonly ChangeWindows _windows;
    private readonly Redactor _redactor;
    private readonly List<string> _queue = new();
    private bool _queuePaused;
    private bool _goalRunning;
    private DateTime? _goalStart;
    private int _goalActions;
    private bool _watchdogFired;
    private Timer? _watchdog;
    private volatile bool _readOnly;

    /// <summary>Local clock (tests replace it).</summary>
    public Func<DateTime> Now { get; set; } = () => DateTime.Now;
    public CommandHistory? History { get; set; }
    public bool ReadOnly => _readOnly;
    public bool ChangeWindowOpen => _windows.IsOpen(Now());
    public string ChangeWindowText => _windows.Describe();
    public IReadOnlyList<string> Queue { get { lock (_lock) return _queue.ToList(); } }
    public bool QueuePaused => _queuePaused;
    public string Redact(string s) => _redactor.Apply(s);

    public void SetReadOnly(bool on)
    {
        _readOnly = on;
        _audit?.Write("mode", ("readOnly", on));
        PublishMode();
    }

    private void PublishMode() => Publish("mode", new JsonObject
    {
        ["readOnly"] = _readOnly, ["changeWindowOpen"] = ChangeWindowOpen, ["changeWindow"] = ChangeWindowText,
    });

    /// <summary>Rules every action passes besides the core's gate: read-only mode types only into search/filter
    /// fields, and nothing runs after the watchdog stopped the goal.</summary>
    private string? ActionPolicy(AgentAction a, Element? target)
    {
        string? reason = null;
        var max = _cfg.Operations.MaxActionsPerGoal;
        if (!_watchdogFired && _goalRunning && max > 0 && _goalActions >= max) FireWatchdog($"동작 {max}회 도달");
        if (_watchdogFired) reason = "stopped by the watchdog (time or action limit for this goal)";
        else if (_readOnly && a.Kind == "type" && !OpsPolicy.IsSearchField(target))
            reason = "read-only mode: typing is only allowed into search or filter fields";
        if (reason != null)
        {
            _audit?.Write("policy_denied", ("action", a.Describe(_cfg.Audit.LogTypedText)), ("target", Target(target)), ("reason", reason));
            Publish("log", new JsonObject { ["level"] = "warn", ["message"] = "정책으로 거부: " + reason });
        }
        return reason;
    }

    private void WatchdogTick()
    {
        if (!_goalRunning || _goalStart is not { } start || _watchdogFired) return;
        var ops = _cfg.Operations;
        string? why = null;
        if (ops.GoalTimeoutSec > 0 && (Now() - start).TotalSeconds > ops.GoalTimeoutSec) why = $"목표 시간 {ops.GoalTimeoutSec}초 초과";
        else if (ops.MaxActionsPerGoal > 0 && _goalActions > ops.MaxActionsPerGoal) why = $"동작 {ops.MaxActionsPerGoal}회 초과";
        if (why != null) FireWatchdog(why);
    }

    private void FireWatchdog(string why)
    {
        lock (_lock)
        {
            if (_watchdogFired) return;
            _watchdogFired = true;
        }
        _queuePaused = true;
        _audit?.Write("watchdog", ("reason", why), ("actions", _goalActions), ("shot", Shot("watchdog", why)));
        Publish("log", new JsonObject { ["level"] = "error", ["message"] = "워치독이 작업을 멈췄습니다: " + why });
        CancelAllPending();
        try { _session?.UserActivity("stop"); } catch (Exception) { }
        PublishQueue();
    }

    // ------------------------------------------------------------------ command queue

    /// <summary>Runs the command now if nothing is running, otherwise queues it.</summary>
    public string? Enqueue(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return "명령이 비어 있습니다";
        bool runNow;
        lock (_cmdLock)
        {
            lock (_lock)
            {
                runNow = !_goalRunning && _queue.Count == 0;
                if (!runNow) { _queue.Add(text); _queuePaused = false; }
            }
            if (runNow) return SayLocked(text);
        }
        _audit?.Write("queue", ("action", "add"), ("reason", text));
        PublishQueue();
        return null;
    }

    public void ClearQueue()
    {
        lock (_lock) _queue.Clear();
        _audit?.Write("queue", ("action", "clear"));
        PublishQueue();
    }

    public void RemoveQueued(int index)
    {
        lock (_lock) if (index >= 0 && index < _queue.Count) _queue.RemoveAt(index);
        PublishQueue();
    }

    public void ResumeQueue()
    {
        _queuePaused = false;
        PublishQueue();
        if (!_goalRunning) RunNextQueued();
    }

    private void RunNextQueued()
    {
        string? next = null;
        lock (_lock)
        {
            if (_queuePaused || _goalRunning || _queue.Count == 0) return;
            next = _queue[0];
            _queue.RemoveAt(0);
        }
        PublishQueue();
        if (Say(next) is { } err) Publish("log", new JsonObject { ["level"] = "error", ["message"] = "큐 실행 실패: " + err });
    }

    private void PublishQueue()
    {
        var arr = new JsonArray();
        foreach (var q in Queue) arr.Add(JsonValue.Create(q));
        Publish("queue", new JsonObject { ["items"] = arr, ["paused"] = _queuePaused });
    }
    public AuditLog? Audit => _audit;

    public ConsoleHost(ConsoleConfig cfg, string baseDir, IDesktop desktop, AuditLog? audit, Func<string?> readKey,
                       string agentPath, Action<string> log)
    {
        _cfg = cfg;
        _baseDir = baseDir;
        _desktop = new TrackingDesktop(desktop);
        _audit = audit;
        _readKey = readKey;
        _agentPath = agentPath;
        _log = log;
        if (cfg.Ui.ConfirmEveryAction) _desktop.Supervise = SuperviseAsync;
        _desktop.Policy = ActionPolicy;
        _windows = new ChangeWindows(cfg.Operations.ChangeWindows);
        _redactor = new Redactor(cfg.Audit.RedactPatterns.Count > 0 ? cfg.Audit.RedactPatterns : Redactor.DefaultPatterns);
        if (audit != null) audit.Redact = _redactor.Apply;
        _readOnly = cfg.Operations.ReadOnlyDefault;
        _watchdog = new Timer(_ => WatchdogTick(), null, 1000, 1000);
    }

    // ------------------------------------------------------------------ lifecycle

    public async Task<bool> StartAgentAsync()
    {
        await StopAgentAsync().ConfigureAwait(false);
        lock (_lock) Errors.RemoveAll(e => e.StartsWith("agent:") || e.StartsWith("llm:"));
        if (Errors.Count > 0)
        {
            Publish("status", new JsonObject { ["state"] = "error", ["message"] = "설정 오류로 에이전트를 시작하지 않았습니다" });
            return false;
        }
        if (await _cfg.CheckLlmEndpointAsync().ConfigureAwait(false) is { } dnsError)
        {
            Fail("llm: " + dnsError);
            return false;
        }
        var key = _readKey();
        KeyPresent = !string.IsNullOrEmpty(key);
        if (!KeyPresent) Warn("LLM API 키가 없습니다 — 설정(⚙)에서 등록하세요. 키 없이 동작하는 사내 엔드포인트면 무시해도 됩니다.");
        try
        {
            var env = _cfg.AgentEnvironment(key, _baseDir);
            _bridge = new AgentBridge(_agentPath, env,
                onStderr: line => _log("[agent] " + line),
                onBadLine: line => _log("[agent stdout?] " + line));
            _bridge.Start();
        }
        catch (Exception ex)
        {
            Fail("agent: skydive-agent를 시작하지 못했습니다: " + ex.Message);
            return false;
        }
        _session = new LiveSession(_bridge, _desktop, ConfirmAsync, OnLiveEvent);
        _session.Start();
        AgentState = "starting";
        Publish("status", new JsonObject { ["state"] = "starting" });
        _audit?.Write("agent_start", ("model", _cfg.Llm.Model), ("llm", HostOf(_cfg.Llm.BaseUrl)), ("pid", _bridge.ProcessId));
        return true;
    }

    public async Task StopAgentAsync()
    {
        CancelAllPending();
        // LiveSession.StopAsync suppresses AgentExited for a deliberate stop.
        if (_session != null) await _session.StopAsync().ConfigureAwait(false);
        _session = null;
        _bridge?.Dispose();
        _bridge = null;
        AgentState = "stopped";
    }

    private int _disposed;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stopping = true;
        _watchdog?.Dispose();
        await StopAgentAsync().ConfigureAwait(false);
        await WriteTimelineFileAsync().ConfigureAwait(false);
        if (Recorder != null) await Recorder.DisposeAsync().ConfigureAwait(false);
        _audit?.Write("console_exit");
        lock (_lock) foreach (var s in _subscribers) s.Writer.TryComplete();
    }

    private void Fail(string message)
    {
        lock (_lock) Errors.Add(message);
        AgentState = "error";
        _log("ERROR " + message);
        Publish("status", new JsonObject { ["state"] = "error", ["message"] = message });
        _audit?.Write("error", ("message", message));
    }

    private void Warn(string message)
    {
        lock (_lock) if (!Warnings.Contains(message)) Warnings.Add(message);
        Publish("log", new JsonObject { ["level"] = "warn", ["message"] = message });
    }

    // ------------------------------------------------------------------ commands from the HUD

    /// <summary>Serialises command submission so "run now" and "queue" decisions cannot race.</summary>
    private readonly object _cmdLock = new();

    public string? Say(string text)
    {
        lock (_cmdLock) return SayLocked(text);
    }

    private string? SayLocked(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return "명령이 비어 있습니다";
        if (text.Length > 4000) return "명령이 너무 깁니다 (4000자 이하)";
        if (_session is not { IsRunning: true }) return "에이전트가 실행 중이 아닙니다";
        CancelAllPending(); // a new command supersedes open supervised approvals
        var shot = Shot("command", text);
        _audit?.Write("command", ("text", text), ("readOnly", _readOnly), ("shot", shot));
        Publish("said", new JsonObject { ["text"] = text, ["shot"] = shot, ["readOnly"] = _readOnly });
        History?.Add(text);
        lock (_lock)
        {
            _goalRunning = true;
            _goalStart = Now();
            _goalActions = 0;
            _watchdogFired = false;
        }
        // The host enforces read-only mode anyway; telling the model avoids pointless attempts.
        var spoken = _readOnly ? "[읽기 전용 모드: 화면을 조회만 하고 어떤 것도 입력·저장·변경하지 마세요] " + text : text;
        try { _session.Say(spoken, true); }
        catch (Exception ex) { _goalRunning = false; return "전송 실패: " + ex.Message; }
        return null;
    }

    /// <summary>Speech started: the core observes and prefills while the user is still talking.</summary>
    public void WarmUp()
    {
        try { _session?.Say("", false); } catch (Exception) { }
    }

    public void Stop(string kind = "stop")
    {
        CancelAllPending();
        if (Queue.Count > 0) { _queuePaused = true; PublishQueue(); }
        bool wasActing = AgentState == "acting";
        try { _session?.UserActivity(kind); } catch (Exception) { }
        if (kind == "stop") _audit?.Write("stop", ("shot", Shot("stop")));
        else if (wasActing) _audit?.Write("takeover", ("kind", kind), ("shot", Shot("takeover", kind)));
    }

    public void Reset()
    {
        CancelAllPending();
        try { _session?.Reset(); } catch (Exception) { }
        _audit?.Write("reset");
        Publish("reset", new JsonObject());
    }

    /// <summary>The operator's answer. Approvals of the gate need a reason (if configured) and, for high-risk
    /// actions, a second approver's ID different from the operator. Returns an error (dialog stays open) or null.</summary>
    public string? Answer(string id, bool approved, string? reason = null, string? approver = null) =>
        AnswerAsync(id, approved, reason, approver).GetAwaiter().GetResult();

    /// <summary>Checks a second approver's own Windows logon (null when this machine cannot: then the typed ID applies).</summary>
    public Func<string, string, string, Task<Skydive.Windows.ApproverResult>?>? VerifyApprover { get; set; }
    public bool ApproverVerifiedByWindows => _cfg.Operations.ApproverAuth == "windows" && VerifyApprover != null;
    private int _verifying;

    public async Task<string?> AnswerAsync(string id, bool approved, string? reason = null, string? approver = null)
    {
        if (!_pending.TryGetValue(id, out var p)) return "이미 닫힌 확인 요청입니다";
        reason = reason?.Trim();
        approver = approver?.Trim();
        bool verified = false;
        string? approverSid = null;
        if (approved && p.Kind == "gate")
        {
            if (_cfg.Operations.RequireApprovalReason && string.IsNullOrEmpty(reason)) return "승인 사유를 입력하세요";
            if (p.FourEyes != null && ApproverVerifiedByWindows)
            {
                if (Interlocked.Exchange(ref _verifying, 1) == 1) return "2차 승인자 인증 창이 이미 열려 있습니다";
                try
                {
                    var target = p.Payload["targetLabel"]?.GetValue<string>() ?? "";
                    var check = VerifyApprover!("Skydive VCF Console — 2차 승인",
                        $"고위험 동작 “{p.FourEyes}”: {p.Payload["summary"]?.GetValue<string>()} {target}\n사유: {reason}\n작업자({Environment.UserName})가 아닌 2차 승인자가 본인 Windows 계정으로 인증하세요.",
                        _cfg.Operations.ApproverGroup);
                    var r = check == null ? null : await check.ConfigureAwait(false);
                    if (r == null) return "2차 승인자 인증을 사용할 수 없습니다";
                    if (!r.Ok)
                    {
                        _audit?.Write("approver_rejected", ("id", id), ("approver2", r.Name), ("reason", r.Error));
                        return r.Error ?? "2차 승인자 인증 실패";
                    }
                    approver = r.Name;
                    approverSid = r.Sid;
                    verified = true;
                }
                finally { Interlocked.Exchange(ref _verifying, 0); }
                if (!_pending.ContainsKey(id)) return "확인 요청이 그사이 닫혔습니다 (계획 변경 또는 정지)";
            }
            else if (p.FourEyes != null)
            {
                if (string.IsNullOrEmpty(approver)) return $"고위험 동작(“{p.FourEyes}”)은 2차 승인자 ID가 필요합니다";
                var me = Environment.UserName;
                if (string.Equals(approver, me, StringComparison.OrdinalIgnoreCase) || string.Equals(approver, Environment.UserDomainName + "\\" + me, StringComparison.OrdinalIgnoreCase))
                    return "2차 승인자는 작업자 본인과 달라야 합니다";
            }
        }
        if (!_pending.TryRemove(id, out _)) return "이미 닫힌 확인 요청입니다";
        _audit?.Write("approval", ("id", id), ("approved", approved), ("reason", reason), ("approver2", approver),
            ("approver2Verified", verified), ("approver2Sid", approverSid), ("fourEyes", p.FourEyes));
        p.Tcs.TrySetResult(approved);
        return null;
    }

    private void CancelAllPending()
    {
        foreach (var id in _pending.Keys.ToList())
            if (_pending.TryRemove(id, out var p))
            {
                p.Tcs.TrySetCanceled();
                Publish("confirm_closed", new JsonObject { ["id"] = id });
            }
    }

    // ------------------------------------------------------------------ confirmations

    private JsonObject DescribeAction(AgentAction a, Element? target)
    {
        var (app, url) = TargetInfo?.Invoke(a.Target) ?? (null, null);
        return new JsonObject
        {
            ["kind"] = a.Kind,
            ["summary"] = a.Describe(),
            ["text"] = a.Kind == "type" ? a.Text : null,
            ["keys"] = a.Keys,
            ["name"] = a.Name,
            ["targetRole"] = target?.Role,
            ["targetLabel"] = target?.Label,
            ["app"] = app ?? _desktop.LastObservation?.App,
            ["url"] = url,
        };
    }

    private async Task<bool> AskAsync(string id, string kind, JsonObject payload, CancellationToken ct, string? fourEyes = null)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = new PendingConfirm(id, kind, payload, tcs, fourEyes);
        payload["id"] = id;
        payload["mode"] = kind;
        Publish("confirm", payload);
        OnAttention?.Invoke();
        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(id, out _)) Publish("confirm_closed", new JsonObject { ["id"] = id });
            tcs.TrySetCanceled();
        });
        return await tcs.Task.ConfigureAwait(false);
    }

    private Task<bool> ConfirmAsync(string id, AgentAction action, string reason, CancellationToken ct)
    {
        var target = _desktop.Lookup(action.Target);
        var payload = DescribeAction(action, target);
        payload["reason"] = reason;
        var shot = Shot("confirm", action.Describe(), target?.Frame);
        payload["shot"] = shot;
        _audit?.Write("confirm_request", ("id", id), ("action", action.Describe(_cfg.Audit.LogTypedText)), ("target", Target(target)), ("reason", reason), ("shot", shot));
        // Host rules answer before the operator is asked: no changes in read-only mode or outside a change window.
        string? deny = _readOnly ? "읽기 전용 모드에서는 변경 동작을 실행하지 않습니다"
            : !ChangeWindowOpen ? $"변경 허용 시간({ChangeWindowText})이 아닙니다" : null;
        if (deny != null)
        {
            _audit?.Write("policy_denied", ("id", id), ("action", action.Describe(_cfg.Audit.LogTypedText)), ("reason", deny));
            Publish("log", new JsonObject { ["level"] = "warn", ["message"] = "자동 거부: " + deny });
            return Task.FromResult(false);
        }
        var fourEyes = OpsPolicy.MatchWord($"{action.Describe(true)} {target?.Label} {reason}", _cfg.Operations.FourEyesWords);
        payload["fourEyes"] = fourEyes;
        payload["needReason"] = _cfg.Operations.RequireApprovalReason;
        payload["operator"] = Environment.UserName;
        payload["approverAuth"] = ApproverVerifiedByWindows ? "windows" : "id";
        return AskAsync(id, "gate", payload, ct, fourEyes);
    }

    private async Task<bool> SuperviseAsync(AgentAction action, Element? target, CancellationToken ct)
    {
        var id = "sv" + Interlocked.Increment(ref _supervisedSeq);
        var payload = DescribeAction(action, target);
        payload["reason"] = "감독 모드: 모든 동작을 승인 후 실행합니다";
        bool ok;
        try { ok = await AskAsync(id, "supervised", payload, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { ok = false; }
        _audit?.Write("supervised_answer", ("id", id), ("action", action.Describe(_cfg.Audit.LogTypedText)), ("approved", ok));
        return ok;
    }

    private static string? Target(Element? e) => e == null ? null : $"{e.Role} \"{ElementBudget.Truncate(e.Label, 80)}\"";

    // ------------------------------------------------------------------ live events -> HUD + audit

    private void OnLiveEvent(LiveEvent e)
    {
        switch (e)
        {
            case LiveEvent.Ready r:
                Model = r.Model;
                AgentState = "idle";
                Publish("status", new JsonObject { ["state"] = "idle", ["model"] = r.Model, ["llm"] = HostOf(r.BaseUrl) });
                break;
            case LiveEvent.StateChanged s:
                AgentState = s.State;
                OnActing?.Invoke(s.State == "acting");
                if (s.State != "acting") CancelAllPending();
                Publish("state", new JsonObject { ["state"] = s.State });
                break;
            case LiveEvent.Observed o:
            {
                var (app, url) = TargetInfo?.Invoke(null) ?? (o.App, null);
                var shot = _desktop.LastObserveShot;
                Publish("observed", new JsonObject
                {
                    ["app"] = app ?? o.App, ["url"] = url, ["elements"] = o.Elements, ["regions"] = o.Regions,
                    ["settledMs"] = o.SettledMs, ["tookMs"] = o.TookMs, ["note"] = o.Note, ["shot"] = shot,
                });
                _audit?.Write("observation", ("obsSeq", (long)o.Seq), ("app", app ?? o.App), ("url", url), ("elements", o.Elements),
                    ("settledMs", (long?)o.SettledMs), ("note", o.Note), ("shot", shot));
                if (o.Note != null && (o.Note.StartsWith("Blocked") || o.Note.Contains("Blocked page")))
                    _audit?.Write("refused_observation", ("app", o.App), ("url", url), ("note", o.Note));
                break;
            }
            case LiveEvent.ActionExecuted x:
            {
                Interlocked.Increment(ref _goalActions);
                var target = _desktop.Lookup(x.Action.Target);
                Publish("action", new JsonObject
                {
                    ["id"] = x.Id, ["kind"] = x.Action.Kind, ["summary"] = x.Action.Describe(), ["targetRole"] = target?.Role,
                    ["targetLabel"] = target?.Label, ["ok"] = x.Outcome.Ok, ["error"] = x.Outcome.Error, ["tookMs"] = x.TookMs,
                    ["keys"] = x.Action.Keys, ["name"] = x.Action.Name, ["textLength"] = x.Action.Text?.TrimEnd('\n').Length,
                    ["enter"] = x.Action.Text?.EndsWith('\n') == true, ["shot"] = _desktop.LastActionShot,
                });
                var (_, url) = TargetInfo?.Invoke(null) ?? (null, null);
                _audit?.Write("action", ("id", x.Id), ("action", x.Action.Describe(_cfg.Audit.LogTypedText)), ("target", Target(target)),
                    ("app", _desktop.LastObservation?.App), ("url", url), ("ok", x.Outcome.Ok), ("error", x.Outcome.Error), ("shot", _desktop.LastActionShot));
                break;
            }
            case LiveEvent.ActionDropped d:
                Publish("action", new JsonObject { ["id"] = d.Id, ["kind"] = d.Action.Kind, ["summary"] = d.Action.Describe(), ["ok"] = false, ["error"] = d.Reason, ["dropped"] = true });
                _audit?.Write("action_dropped", ("id", d.Id), ("action", d.Action.Describe(_cfg.Audit.LogTypedText)), ("reason", d.Reason));
                break;
            case LiveEvent.ConfirmAnswered c:
                Publish("confirm_closed", new JsonObject { ["id"] = c.Id, ["approved"] = c.Approved });
                _audit?.Write("confirm_answer", ("id", c.Id), ("approved", c.Approved));
                break;
            case LiveEvent.ConfirmWithdrawn w:
                if (_pending.TryRemove(w.Id, out var p)) p.Tcs.TrySetCanceled();
                Publish("confirm_closed", new JsonObject { ["id"] = w.Id, ["withdrawn"] = true });
                _audit?.Write("confirm_withdrawn", ("id", w.Id));
                break;
            case LiveEvent.MetricsReported m:
                Publish("metrics", new JsonObject { ["step"] = m.Metrics.Step, ["ttftMs"] = m.Metrics.TtftMs, ["firstActionMs"] = m.Metrics.FirstActionMs, ["totalMs"] = m.Metrics.TotalMs, ["actions"] = m.Metrics.Actions });
                break;
            case LiveEvent.Log l:
                if (l.Level != "debug") Publish("log", new JsonObject { ["level"] = l.Level, ["message"] = l.Message });
                _log($"[{l.Level}] {l.Message}");
                break;
            case LiveEvent.Finished f:
            {
                var shot = Shot("result", f.Summary);
                Publish("finished", new JsonObject { ["summary"] = f.Summary, ["steps"] = f.Steps, ["ok"] = f.Ok, ["shot"] = shot });
                _audit?.Write("goal_end", ("ok", f.Ok), ("steps", f.Steps), ("summary", f.Summary), ("shot", shot));
                _ = WriteTimelineFileAsync();
                bool watchdog;
                lock (_lock) { _goalRunning = false; _goalStart = null; watchdog = _watchdogFired; }
                if (!f.Ok && _cfg.Operations.StopQueueOnFailure && Queue.Count > 0)
                {
                    _queuePaused = true;
                    Publish("log", new JsonObject { ["level"] = "warn", ["message"] = "명령이 완료되지 않아 큐를 멈췄습니다 (큐에서 재개)" });
                    PublishQueue();
                }
                else if (!watchdog) _ = Task.Delay(400).ContinueWith(_ => RunNextQueued());
                break;
            }
            case LiveEvent.Error er:
                Publish("log", new JsonObject { ["level"] = "error", ["message"] = er.Message });
                _audit?.Write("agent_error", ("message", er.Message));
                break;
            case LiveEvent.AgentExited:
            {
                AgentState = "exited";
                CancelAllPending();
                lock (_lock) { _goalRunning = false; _queuePaused = _queue.Count > 0; }
                _audit?.Write("agent_exit");
                // Restart automatically (2 s, 5 s, 15 s), at most 3 times in 5 minutes: a crash must not leave the
                // operator without a console, and a crash loop must not hammer the LLM.
                var now = DateTime.UtcNow;
                _restarts.RemoveAll(t => now - t > TimeSpan.FromMinutes(5));
                if (_stopping || _restarts.Count >= 3)
                {
                    Publish("status", new JsonObject { ["state"] = "exited", ["message"] = _stopping ? "에이전트가 종료되었습니다" : "에이전트가 반복해서 종료되어 자동 재시작을 멈췄습니다 (⚙ → 에이전트 재시작)" });
                    break;
                }
                _restarts.Add(now);
                var delay = new[] { 2, 5, 15 }[_restarts.Count - 1];
                Publish("status", new JsonObject { ["state"] = "exited", ["message"] = $"에이전트가 예기치 않게 종료되었습니다 — {delay}초 뒤 다시 시작합니다 (대화 맥락은 초기화됩니다)" });
                _ = Task.Delay(TimeSpan.FromSeconds(delay)).ContinueWith(async _ =>
                {
                    if (_stopping) return;
                    _audit?.Write("agent_restart", ("attempt", _restarts.Count));
                    await StartAgentAsync().ConfigureAwait(false);
                    PublishQueue();
                });
                break;
            }
        }
    }

    /// <summary>The session's timeline page (images linked by <paramref name="imageUrl"/>), or null without recording.</summary>
    public async Task<string?> TimelineHtmlAsync(Func<string, string> imageUrl)
    {
        if (_audit?.CurrentFile is not { } file || Recorder is not { } rec) return null;
        await rec.FlushAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return TimelineReport.Html(TimelineReport.Read(file, _audit.SessionId), _audit.SessionId, imageUrl);
    }

    /// <summary>Keeps <c>timeline.html</c> next to the pictures (relative links) for auditors and offline viewing.</summary>
    public async Task WriteTimelineFileAsync()
    {
        try
        {
            if (Recorder is not { } rec || await TimelineHtmlAsync(n => n).ConfigureAwait(false) is not { } html) return;
            await File.WriteAllTextAsync(Path.Combine(rec.SessionDir, "timeline.html"), html).ConfigureAwait(false);
        }
        catch (Exception ex) { _log("timeline.html: " + ex.Message); }
    }

    /// <summary>The session's inspection report (Markdown); also kept as report.md next to the screenshots.</summary>
    public async Task<string?> ReportMarkdownAsync()
    {
        if (_audit?.CurrentFile is not { } file) return null;
        if (Recorder != null) await Recorder.FlushAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var md = SessionReport.Markdown(TimelineReport.Read(file, _audit.SessionId), _audit.SessionId,
            Environment.UserDomainName + "\\" + Environment.UserName, Environment.MachineName);
        if (Recorder != null)
            try { await File.WriteAllTextAsync(Path.Combine(Recorder.SessionDir, "report.md"), md).ConfigureAwait(false); } catch (IOException) { }
        return md;
    }

    public static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Authority : url;

    // ------------------------------------------------------------------ event stream

    private static readonly System.Text.Json.JsonSerializerOptions PublishJson = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    public void Publish(string type, JsonObject data)
    {
        foreach (var key in data.Select(kv => kv.Key).ToList())
            if (data[key] is JsonValue v && v.TryGetValue(out string? str) && str != null) data[key] = _redactor.Apply(str);
        data["type"] = type;
        data["ts"] = DateTimeOffset.Now.ToString("HH:mm:ss");
        var line = data.ToJsonString(PublishJson);
        lock (_lock)
        {
            if (type is not ("confirm" or "confirm_closed"))
            {
                _history.AddLast(line);
                while (_history.Count > 400) _history.RemoveFirst();
            }
            foreach (var s in _subscribers) s.Writer.TryWrite(line);
        }
    }

    public (ChannelReader<string> Reader, Action Unsubscribe) Subscribe()
    {
        var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(2000) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock)
        {
            foreach (var h in _history) ch.Writer.TryWrite(h);
            foreach (var p in _pending.Values) ch.Writer.TryWrite(Confirmline(p));
            _subscribers.Add(ch);
        }
        return (ch.Reader, () => { lock (_lock) _subscribers.Remove(ch); ch.Writer.TryComplete(); });
    }

    private static string Confirmline(PendingConfirm p)
    {
        var o = (JsonObject)p.Payload.DeepClone();
        o["type"] = "confirm";
        return o.ToJsonString(PublishJson);
    }
}
