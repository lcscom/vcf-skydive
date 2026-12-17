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
    /// <summary>Every observation, after it is recorded (session-expiry detection).</summary>
    public Action<Observation>? Observed { get; set; }
    /// <summary>Answers an action instead of the desktop (rehearsal and guide modes): non-null = not performed.</summary>
    public Func<AgentAction, Element?, ActionOutcome?>? Intercept { get; set; }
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
        Observed?.Invoke(o);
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
        if (Intercept?.Invoke(action, action.Kind == "type" ? target : Lookup(action.Target)) is { } answered) return answered;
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

    // ------------------------------------------------------------------ how actions run: 실행 / 리허설 / 안내
    /// <summary>run = act; rehearse = decide every step but send no input (dry-run); guide = point at where the
    /// operator should click and explain, never click (show-me).</summary>
    public string ExecMode { get; private set; } = "run";
    /// <summary>Show where a rehearsed or guided action would land (Windows: the agent cursor and a ring).</summary>
    public Action<double[], string, string>? OnHint { get; set; }
    private QuickCommands.Quick? _lastQuick;

    public string? SetExecMode(string mode)
    {
        if (mode is not ("run" or "rehearse" or "guide")) return "실행 방식은 run, rehearse, guide 중 하나입니다";
        ExecMode = mode;
        _audit?.Write("mode", ("execMode", mode));
        PublishMode();
        return null;
    }

    private ActionOutcome? InterceptAction(AgentAction a, Element? target)
    {
        // Opening the target app changes no data and is needed to see it: it runs in every mode.
        if (ExecMode == "run" || a.Kind is "wait" or "done" or "ask" or "open_app") return null;
        var what = a.Describe(_cfg.Audit.LogTypedText);
        if (target?.Frame is { Length: 4 } fr) OnHint?.Invoke(fr, $"{a.Describe()} {target.Label}".Trim(), ExecMode);
        _audit?.Write(ExecMode == "guide" ? "guided_action" : "rehearsed_action", ("action", what), ("target", Target(target)));
        Publish("log", new JsonObject { ["level"] = "info", ["message"] = (ExecMode == "guide" ? "🧭 안내: " : "🧪 리허설(실행 안 함): ") + a.Describe() + (target != null ? $" → {target.Role} “{ElementBudget.Truncate(target.Label, 60)}”" : "") });
        return ActionOutcome.Success;
    }

    // ------------------------------------------------------------------ session expiry: pause, sign in, continue
    private sealed record GoalRecord(string Text, string? Shown, string? Source, bool ForceReadOnly, GoalKind Kind, ChangeControl.Plan? Plan);
    private GoalRecord? _lastGoal;
    private volatile bool _loginPaused;
    private GoalRecord? _pausedGoal;
    private bool _goalSawLogin;
    private int _goalObservations;
    public bool LoginRequired => _loginPaused;

    /// <summary>A sign-in form appearing in the middle of a goal (it was not there when the goal started) means the
    /// console session expired: stop, tell the operator, keep the goal to continue after they sign in.
    /// The agent never types passwords, so it could not go on anyway.</summary>
    private void OnObserved(Observation o)
    {
        bool login = o.Ui.Any(e => e.Role == "passwordfield");
        bool running;
        lock (_lock) running = _goalRunning;
        if (!running) return;
        if (++_goalObservations == 1) { _goalSawLogin = login; return; }
        if (!login || _goalSawLogin || _loginPaused) return;
        _loginPaused = true;
        _pausedGoal = _lastGoal is { } lg ? lg with { Plan = _runningPlan ?? lg.Plan } : null;
        var (app, url) = TargetInfo?.Invoke(null) ?? (o.App, null);
        _audit?.Write("login_required", ("app", app ?? o.App), ("url", url), ("goal", _pausedGoal?.Shown ?? _pausedGoal?.Text), ("shot", Shot("login", "session expired")));
        Publish("login", new JsonObject { ["state"] = "required", ["app"] = app ?? o.App, ["url"] = url, ["goal"] = _pausedGoal?.Shown ?? _pausedGoal?.Text });
        Publish("log", new JsonObject { ["level"] = "warn", ["message"] = "🔐 로그인 화면이 나타나 작업을 멈췄습니다 (세션 만료). 로그인한 뒤 '이어서 계속'을 누르세요." });
        OnAttention?.Invoke();
        try { _session?.UserActivity("login_required"); } catch (Exception) { }
    }

    /// <summary>After the operator signed in again: continue the goal that was paused (from the current screen).</summary>
    public async Task<string?> ResumeAfterLoginAsync()
    {
        if (!_loginPaused || _pausedGoal is not { } g) return "로그인 때문에 멈춘 작업이 없습니다";
        lock (_lock) if (_goalRunning) return "아직 작업이 멈추는 중입니다. 잠시 뒤 다시 누르세요";
        var o = await _desktop.ObserveAsync().ConfigureAwait(false);
        if (o.Ui.Any(e => e.Role == "passwordfield")) return "아직 로그인 화면입니다. 콘솔에 로그인한 뒤 누르세요";
        _loginPaused = false;
        _pausedGoal = null;
        _audit?.Write("login_resumed", ("goal", g.Shown ?? g.Text));
        Publish("login", new JsonObject { ["state"] = "resumed" });
        const string again = "[로그인 후 이어서: 세션이 만료되어 멈췄던 작업입니다. 이미 끝난 단계는 화면을 보고 건너뛰고, 남은 단계만 하세요.] ";
        lock (_cmdLock)
        {
            _goalSource = g.Source;
            _goalForceReadOnly = g.ForceReadOnly;
            if (g.Kind == GoalKind.ExecutingPlan && g.Plan is { } plan)
            {
                _runningPlan = plan;
                _goalKind = GoalKind.ExecutingPlan;
                return SayLocked(again + ChangeControl.ExecuteApproved(plan, _ticket), shown: $"[로그인 후 이어서 · 계획 실행 {plan.Id}] {plan.Goal}");
            }
            if (g.Kind == GoalKind.Planning && _planGoal is { } goal)
            {
                _goalKind = GoalKind.Planning;
                return SayLocked(ChangeControl.PlanRequest(goal), shown: "[로그인 후 이어서 · 계획] " + goal);
            }
            _goalKind = GoalKind.Normal;
            return SayLocked(again + (g.Shown ?? g.Text), shown: "[로그인 후 이어서] " + (g.Shown ?? g.Text));
        }
    }

    // ------------------------------------------------------------------ change control (CR number, plans)
    private enum GoalKind { Normal, Planning, ExecutingPlan }
    private volatile GoalKind _goalKind = GoalKind.Normal;
    private string? _ticket;
    private long _planSeq;
    private string? _planGoal;
    private ChangeControl.Plan? _pendingPlan, _runningPlan;
    public string? Ticket => _ticket;
    public ChangeControl.Plan? PendingPlan => _pendingPlan;
    /// <summary>Read-only while the agent writes a plan, whatever the mode switch says.</summary>
    private bool EffectiveReadOnly => _readOnly || _goalKind == GoalKind.Planning || _goalForceReadOnly;
    /// <summary>The running goal is read-only whatever the switch says (an inspection job from another agent).</summary>
    private volatile bool _goalForceReadOnly;
    /// <summary>Who gave the running goal: null = the operator in the HUD, else e.g. "claude-code".</summary>
    private string? _goalSource;
    public string? GoalSource => _goalSource;
    /// <summary>Nothing running, nothing queued, no plan waiting for a person.</summary>
    public bool IsIdle { get { lock (_lock) return !_goalRunning && _queue.Count == 0 && _pendingPlan == null; } }

    /// <summary>A command from another agent (see JobManager): tagged with its source in the audit log and HUD,
    /// and optionally forced read-only for this goal.</summary>
    public string? SayFrom(string source, string text, bool readOnly)
    {
        lock (_cmdLock)
        {
            lock (_lock) if (_goalRunning) return "실행 중인 명령이 있습니다";
            if (_goalKind != GoalKind.Normal) _goalKind = GoalKind.Normal;
            _goalSource = source;
            _goalForceReadOnly = readOnly;
            var err = SayLocked(text);
            if (err != null) { _goalSource = null; _goalForceReadOnly = false; }
            return err;
        }
    }

    public string? RequestPlanFrom(string source, string goal)
    {
        _goalSource = source;
        var err = RequestPlan(goal);
        if (err != null) _goalSource = null;
        return err;
    }

    /// <summary>Reads the screen now (no action), for another agent's question "what is on screen?".</summary>
    public Task<Observation> ObserveNowAsync(CancellationToken ct = default) => _desktop.ObserveAsync(ct);
    public string? ShotPath(string? name) => name != null && Recorder is { } r && !name.Contains('/') && !name.Contains('\\') ? Path.Combine(r.SessionDir, name) : null;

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
        ["ticket"] = _ticket, ["ticketRequired"] = _cfg.Operations.ChangeTicket.Required, ["ticketLabel"] = _cfg.Operations.ChangeTicket.Label,
        ["requirePlan"] = _cfg.Operations.RequirePlan, ["execMode"] = ExecMode,
    });

    /// <summary>Sets (or clears, with an empty value) the session's change request number.</summary>
    public string? SetTicket(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            _ticket = null;
            _audit?.Write("change_ticket", ("ticket", null));
        }
        else
        {
            var (t, err) = ChangeControl.CheckTicket(input, _cfg.Operations.ChangeTicket);
            if (err != null) return err;
            _ticket = t;
            _audit?.Write("change_ticket", ("ticket", t));
        }
        PublishMode();
        return null;
    }

    /// <summary>Asks for a change plan: a read-only run whose summary is the plan, shown to the operator.</summary>
    public string? RequestPlan(string goal)
    {
        goal = goal.Trim();
        if (goal.Length == 0) return "계획할 작업을 입력하세요";
        lock (_cmdLock)
        {
            lock (_lock) if (_goalRunning) return "실행 중인 명령이 끝난 뒤에 계획을 요청하세요";
            _pendingPlan = null;
            _planGoal = goal;
            _goalKind = GoalKind.Planning;
            _audit?.Write("plan_request", ("goal", goal), ("ticket", _ticket));
            Publish("plan", new JsonObject { ["state"] = "writing", ["goal"] = goal });
            var err = SayLocked(ChangeControl.PlanRequest(goal), shown: "[계획] " + goal);
            if (err != null) _goalKind = GoalKind.Normal;
            return err;
        }
    }

    /// <summary>Approves the pending plan and runs it. Change rules apply here already, so an approval that the
    /// gate would refuse later is refused now.</summary>
    public string? ApprovePlan(string id, string? reason)
    {
        reason = reason?.Trim();
        lock (_cmdLock)
        {
            if (_pendingPlan is not { } plan || plan.Id != id) return "승인할 계획이 없습니다 (이미 처리되었거나 새 계획이 작성되었습니다)";
            lock (_lock) if (_goalRunning) return "실행 중인 명령이 끝난 뒤에 승인하세요";
            if (_readOnly) return "읽기 전용 모드입니다: 변경하려면 모드를 끄세요";
            if (!ChangeWindowOpen) return $"변경 허용 시간({ChangeWindowText})이 아닙니다";
            if (_cfg.Operations.ChangeTicket.Required && _ticket == null) return $"{_cfg.Operations.ChangeTicket.Label}를 먼저 입력하세요";
            if (_cfg.Operations.RequireApprovalReason && string.IsNullOrEmpty(reason)) return "승인 사유를 입력하세요";
            _pendingPlan = null;
            _audit?.Write("plan_approved", ("planId", plan.Id), ("planSha256", plan.Sha256), ("ticket", _ticket), ("reason", reason),
                ("operator", Environment.UserDomainName + "\\" + Environment.UserName));
            _runningPlan = plan;
            _goalKind = GoalKind.ExecutingPlan;
            Publish("plan", new JsonObject { ["state"] = "running", ["id"] = plan.Id });
            var err = SayLocked(ChangeControl.ExecuteApproved(plan, _ticket), shown: $"[계획 실행 {plan.Id}] {plan.Goal}");
            if (err != null) { _goalKind = GoalKind.Normal; _runningPlan = null; }
            return err;
        }
    }

    /// <summary>Rejects the pending plan; with a note, asks for a revised plan.</summary>
    public string? RejectPlan(string id, string? note)
    {
        note = note?.Trim();
        if (_pendingPlan is not { } plan || plan.Id != id) return "반려할 계획이 없습니다";
        _pendingPlan = null;
        _audit?.Write("plan_rejected", ("planId", plan.Id), ("planSha256", plan.Sha256), ("note", note));
        Publish("plan", new JsonObject { ["state"] = "closed", ["id"] = plan.Id });
        return string.IsNullOrEmpty(note) ? null : RequestPlan(plan.Goal + "\n수정 요청: " + note);
    }

    private void EndPlanGoal(bool ok, string summary)
    {
        var kind = _goalKind;
        _goalKind = GoalKind.Normal;
        if (_loginPaused && kind is GoalKind.Planning or GoalKind.ExecutingPlan) return; // continues after sign-in
        if (kind == GoalKind.Planning && _planGoal is { } goal)
        {
            var problem = ChangeControl.PlanProblem(ok, summary);
            var plan = ChangeControl.MakePlan(Interlocked.Increment(ref _planSeq), goal, summary, DateTimeOffset.Now);
            if (problem == null) _pendingPlan = plan;
            _audit?.Write("plan", ("planId", plan.Id), ("planSha256", plan.Sha256), ("goal", goal), ("steps", plan.Steps),
                ("text", plan.Text), ("problem", problem), ("ticket", _ticket), ("shot", Shot("plan", plan.Id)));
            Publish("plan", new JsonObject
            {
                ["state"] = problem == null ? "ready" : "failed", ["id"] = plan.Id, ["goal"] = goal, ["text"] = Redact(plan.Text),
                ["steps"] = plan.Steps, ["sha256"] = plan.Sha256, ["problem"] = problem,
                ["needReason"] = _cfg.Operations.RequireApprovalReason, ["ticket"] = _ticket,
                ["ticketRequired"] = _cfg.Operations.ChangeTicket.Required, ["ticketLabel"] = _cfg.Operations.ChangeTicket.Label,
            });
            OnAttention?.Invoke();
        }
        else if (kind == GoalKind.ExecutingPlan && _runningPlan is { } run)
        {
            _audit?.Write("plan_executed", ("planId", run.Id), ("planSha256", run.Sha256), ("ok", ok), ("summary", summary), ("ticket", _ticket));
            Publish("plan", new JsonObject { ["state"] = "done", ["id"] = run.Id, ["ok"] = ok });
            _runningPlan = null;
        }
    }

    /// <summary>Rules every action passes besides the core's gate: read-only mode types only into search/filter
    /// fields, and nothing runs after the watchdog stopped the goal.</summary>
    private string? ActionPolicy(AgentAction a, Element? target)
    {
        string? reason = null;
        var max = _cfg.Operations.MaxActionsPerGoal;
        if (!_watchdogFired && _goalRunning && max > 0 && _goalActions >= max) FireWatchdog($"동작 {max}회 도달");
        if (_watchdogFired) reason = "stopped by the watchdog (time or action limit for this goal)";
        else if (EffectiveReadOnly && a.Kind == "type" && !OpsPolicy.IsSearchField(target))
            reason = _goalKind == GoalKind.Planning ? "plan mode: inspect only; write the plan in the summary"
                : "read-only mode: typing is only allowed into search or filter fields";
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
        _desktop.Intercept = InterceptAction;
        _desktop.Observed = OnObserved;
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
        if (QuickCommands.Parse(text, _lastQuick) is { } quick)
        {
            lock (_lock) if (_goalRunning) goto agent; // while acting, words go to the agent (it may be a correction)
            _ = RunQuickAsync(quick, text.Trim());
            return null;
        }
    agent:
        lock (_cmdLock)
        {
            // A plain command is never a plan run: plans start only through RequestPlan / ApprovePlan.
            if (_goalKind != GoalKind.Normal && !_goalRunning) _goalKind = GoalKind.Normal;
            if (!_goalRunning) { _goalSource = null; _goalForceReadOnly = false; }
            return SayLocked(text);
        }
    }

    /// <param name="shown">What the HUD, history and audit show instead of the full text sent to the agent
    /// (plan prompts carry long instructions); the full text is audited as <c>sent</c>.</param>
    private string? SayLocked(string text, string? shown = null)
    {
        text = text.Trim();
        if (text.Length == 0) return "명령이 비어 있습니다";
        if (text.Length > 12000 || (shown == null && text.Length > 4000)) return "명령이 너무 깁니다 (4000자 이하)";
        if (_session is not { IsRunning: true }) return "에이전트가 실행 중이 아닙니다";
        CancelAllPending(); // a new command supersedes open supervised approvals
        var label = shown ?? text;
        _lastGoal = new GoalRecord(text, shown, _goalSource, _goalForceReadOnly, _goalKind, _runningPlan);
        _goalObservations = 0;
        _goalSawLogin = false;
        var shot = Shot("command", label);
        _audit?.Write("command", ("text", label), ("sent", shown != null ? text : null), ("readOnly", EffectiveReadOnly), ("ticket", _ticket), ("source", _goalSource),
            ("execMode", ExecMode == "run" ? null : ExecMode),
            ("planId", _goalKind == GoalKind.ExecutingPlan ? _runningPlan?.Id : null), ("shot", shot));
        Publish("said", new JsonObject { ["text"] = label, ["shot"] = shot, ["readOnly"] = EffectiveReadOnly, ["source"] = _goalSource, ["execMode"] = ExecMode });
        if (shown == null) History?.Add(text);
        lock (_lock)
        {
            _goalRunning = true;
            _goalStart = Now();
            _goalActions = 0;
            _watchdogFired = false;
        }
        // The host enforces read-only mode anyway; telling the model avoids pointless attempts.
        var spoken = (_readOnly || _goalForceReadOnly) && _goalKind == GoalKind.Normal ? "[읽기 전용 모드: 화면을 조회만 하고 어떤 것도 입력·저장·변경하지 마세요] " + text : text;
        if (_goalKind == GoalKind.Normal && ExecMode == "rehearse")
            spoken = "[리허설 모드: 동작은 실제로 실행되지 않고 화면에 표시만 됩니다. 화면이 바뀌지 않아도 각 단계를 한 번씩 순서대로 표시하고, 마지막에 done의 summary로 단계와 승인이 필요한 지점을 요약하세요.] " + spoken;
        else if (_goalKind == GoalKind.Normal && ExecMode == "guide")
            spoken = "[안내 모드: 직접 조작하지 마세요. 사용자가 눌러야 할 곳 하나를 click으로 가리키면 화면에 표시됩니다. 가리킨 뒤 바로 done의 summary에 메뉴 경로와 할 일을 단계별로 설명하세요.] " + spoken;
        try { _session.Say(spoken, true); }
        catch (Exception ex) { _goalRunning = false; return "전송 실패: " + ex.Message; }
        return null;
    }

    /// <summary>A quick command: no model, but the same policy, audit trail and screenshots as an agent action.</summary>
    private async Task RunQuickAsync(QuickCommands.Quick q, string text)
    {
        _lastQuick = q;
        var shot = Shot("command", text);
        _audit?.Write("command", ("text", text), ("quick", q.Name), ("readOnly", EffectiveReadOnly), ("shot", shot));
        Publish("said", new JsonObject { ["text"] = text, ["shot"] = shot, ["readOnly"] = EffectiveReadOnly, ["quick"] = q.Name });
        History?.Add(text);
        ActionOutcome r;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await _desktop.ObserveAsync().ConfigureAwait(false); // the target window for keys and scrolling
            r = await _desktop.PerformAsync(q.Action).ConfigureAwait(false);
        }
        catch (Exception ex) { r = ActionOutcome.Failure(ex.Message); }
        _audit?.Write("action", ("id", "quick"), ("action", q.Action.Describe()), ("quick", q.Name), ("ok", r.Ok), ("error", r.Error), ("shot", _desktop.LastActionShot));
        Publish("quick", new JsonObject { ["name"] = q.Name, ["ok"] = r.Ok, ["error"] = r.Error, ["tookMs"] = sw.ElapsedMilliseconds, ["shot"] = _desktop.LastActionShot });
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
        _pendingPlan = null;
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
            ("approver2Verified", verified), ("approver2Sid", approverSid), ("fourEyes", p.FourEyes), ("ticket", _ticket),
            ("planId", p.Payload["planId"]?.GetValue<string>()));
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
        // A close-up of what would be touched, shown inside the approval card (opendive's approval preview).
        if (target?.Frame is { Length: 4 } fr && _desktop.Recorder is { } rec)
            payload["zoom"] = rec.Shot("confirm-zoom", action.Describe(), fr, _desktop.Masks, Imaging.Around(fr, Math.Max(140, fr[2] * 0.6), Math.Max(70, fr[3] * 1.5)));
        _audit?.Write("confirm_request", ("id", id), ("action", action.Describe(_cfg.Audit.LogTypedText)), ("target", Target(target)), ("reason", reason), ("shot", shot));
        // Host rules answer before the operator is asked: no changes in read-only mode or outside a change window.
        if (ExecMode != "run")
        {
            // Nothing will be sent anyway: show where the approval would be asked and go on.
            _audit?.Write("would_confirm", ("id", id), ("action", action.Describe(_cfg.Audit.LogTypedText)), ("reason", reason), ("execMode", ExecMode));
            Publish("log", new JsonObject { ["level"] = "warn", ["message"] = $"{(ExecMode == "guide" ? "🧭" : "🧪")} 실제 실행이면 여기서 승인을 받습니다: {action.Describe()} {target?.Label}" });
            return Task.FromResult(true);
        }
        var ops = _cfg.Operations;
        string? deny = _goalKind == GoalKind.Planning ? "계획 모드에서는 변경 동작을 실행하지 않습니다 (계획만 작성)"
            : _readOnly || _goalForceReadOnly ? "읽기 전용 모드에서는 변경 동작을 실행하지 않습니다" + (_goalForceReadOnly && !_readOnly ? $" ({_goalSource} 작업은 조회 전용)" : "")
            : !ChangeWindowOpen ? $"변경 허용 시간({ChangeWindowText})이 아닙니다"
            : ops.ChangeTicket.Required && _ticket == null ? $"{ops.ChangeTicket.Label}가 없습니다 (HUD에서 입력)"
            : ops.RequirePlan && _goalKind != GoalKind.ExecutingPlan ? "승인된 변경 계획 없이 변경할 수 없습니다 (📋 계획으로 요청하세요)"
            : null;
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
        payload["ticket"] = _ticket;
        payload["planId"] = _goalKind == GoalKind.ExecutingPlan ? _runningPlan?.Id : null;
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
                // The goal is over before anyone hears about it: a client reacting to "finished" or to a plan
                // (an operator's click, Claude Code's next job) must find the console free, not "still running".
                bool watchdog;
                lock (_lock) { _goalRunning = false; _goalStart = null; watchdog = _watchdogFired; }
                var shot = Shot("result", f.Summary);
                _audit?.Write("goal_end", ("ok", f.Ok), ("steps", f.Steps), ("summary", f.Summary), ("shot", shot));
                _goalForceReadOnly = false;
                Publish("finished", new JsonObject { ["summary"] = f.Summary, ["steps"] = f.Steps, ["ok"] = f.Ok, ["shot"] = shot });
                EndPlanGoal(f.Ok, f.Summary);
                if (_goalKind == GoalKind.Normal && _pendingPlan == null) { _goalSource = null; }
                _ = WriteTimelineFileAsync();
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
                if (_goalKind != GoalKind.Normal) EndPlanGoal(false, "에이전트가 종료되었습니다");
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
        if (_audit == null || Recorder is not { } rec) return null;
        await rec.FlushAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        return TimelineReport.Html(TimelineReport.ReadSession(_audit.Directory, _audit.SessionId), _audit.SessionId, imageUrl);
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
        if (_audit == null) return null;
        if (Recorder != null) await Recorder.FlushAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        var md = SessionReport.Markdown(TimelineReport.ReadSession(_audit.Directory, _audit.SessionId), _audit.SessionId,
            Environment.UserDomainName + "\\" + Environment.UserName, Environment.MachineName);
        if (Recorder != null)
            try { await File.WriteAllTextAsync(Path.Combine(Recorder.SessionDir, "report.md"), md).ConfigureAwait(false); } catch (IOException) { }
        return md;
    }

    /// <summary>Builds the session's evidence package (증적 패키지) under <c>audit/evidence/</c>.</summary>
    public async Task<Evidence.Result> BuildEvidenceAsync()
    {
        if (_audit == null) throw new InvalidOperationException("감사 로그가 없어 증적 패키지를 만들 수 없습니다");
        var md = await ReportMarkdownAsync().ConfigureAwait(false) ?? "";
        var timeline = await TimelineHtmlAsync(n => n).ConfigureAwait(false);
        var name = $"evidence-{DateTime.Now:yyyyMMdd-HHmmss}-{_audit.SessionId}{(_ticket != null ? "-" + _ticket : "")}.zip";
        var path = Path.Combine(_audit.Directory, "evidence", name);
        var info = new Dictionary<string, string?>
        {
            ["user"] = Environment.UserDomainName + "\\" + Environment.UserName, ["host"] = Environment.MachineName,
            ["console"] = typeof(ConsoleHost).Assembly.GetName().Version?.ToString(), ["ticket"] = _ticket,
        };
        var r = await Task.Run(() => Evidence.Build(_audit.Directory, _audit.SessionId, Recorder?.SessionDir, md, timeline, path, info)).ConfigureAwait(false);
        _audit.Write("evidence", ("file", path), ("manifestSha256", r.ManifestSha256), ("auditLines", r.AuditLines), ("shots", r.Shots), ("ticket", _ticket));
        return r;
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
