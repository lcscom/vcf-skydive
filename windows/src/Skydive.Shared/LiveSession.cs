using System.Diagnostics;
using System.Threading.Channels;

namespace Skydive;

/// <summary>What a live session reports, for the HUD, the log and the audit trail.</summary>
public abstract record LiveEvent
{
    public sealed record Ready(string Model, string BaseUrl) : LiveEvent;
    /// <summary>The core's live state: idle, acting or paused.</summary>
    public sealed record StateChanged(string State) : LiveEvent;
    public sealed record Observed(ulong Seq, string App, int Elements, int? Regions, ulong? SettledMs, ulong AtMs, ulong TookMs, string? Note) : LiveEvent;
    public sealed record ActionExecuted(string Id, uint Step, AgentAction Action, ActionOutcome Outcome, ulong AtMs, ulong TookMs) : LiveEvent;
    /// <summary>An action that arrived after the user took over (or after Stop) and was not executed.</summary>
    public sealed record ActionDropped(string Id, uint Step, AgentAction Action, string Reason) : LiveEvent;
    public sealed record ConfirmRequested(string Id, AgentAction Action, string Reason) : LiveEvent;
    public sealed record ConfirmAnswered(string Id, bool Approved) : LiveEvent;
    /// <summary>An open confirmation must close unanswered: the user took over, re-planned or the goal ended.</summary>
    public sealed record ConfirmWithdrawn(string Id) : LiveEvent;
    public sealed record MetricsReported(Metrics Metrics) : LiveEvent;
    public sealed record Log(string Level, string Message) : LiveEvent;
    /// <summary>A goal ended (done / ask / stuck / max steps); the session keeps running.</summary>
    public sealed record Finished(string Summary, uint Steps, bool Ok) : LiveEvent;
    public sealed record Error(string Message) : LiveEvent;
    public sealed record UnknownMessage(string Type) : LiveEvent;
    /// <summary>The core's event stream ended (process exited).</summary>
    public sealed record AgentExited : LiveEvent;
}

/// <summary>
/// Live mode (protocol v0.3): one pump over the agent's events for the life of the agent process.
/// Port of the macOS host's <c>LiveSession</c>, with the same rules:
/// <list type="bullet">
/// <item>Takeover: after <see cref="UserActivity"/> while the core acts, every arriving action is answered
/// <c>ok=false, "paused by user"</c> without touching the desktop, until the core reports a state other than acting.</item>
/// <item>Confirmations: while a dialog is open, actions and observation requests are held back and handled in
/// order afterwards. A takeover, a new final utterance, Stop or a non-acting state withdraws the dialog, and its
/// answer is never sent.</item>
/// <item>Action ids are unique per agent process, so a re-sent id is answered from the first result, never run twice.</item>
/// </list>
/// </summary>
public sealed class LiveSession
{
    public delegate Task<bool> ConfirmHandler(string id, AgentAction action, string reason, CancellationToken ct);

    public const string PausedError = "paused by user";
    public const ulong DefaultSettleMs = 3000;

    private abstract record Input
    {
        public sealed record Agent(AgentEvent Event) : Input;
        public sealed record ConfirmDone(string Id, bool Approved) : Input;
        public sealed record Drain : Input;
        public sealed record AgentEnded : Input;
    }

    private readonly IAgentTransport _transport;
    private readonly IDesktop _desktop;
    private readonly ConfirmHandler _confirm;
    private readonly Action<LiveEvent> _onEvent;
    private readonly Channel<Input> _inputs = Channel.CreateUnbounded<Input>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stopCts = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private Task? _pump, _forwarder;
    private bool _stopped;
    private bool _userInControl;
    private bool _utteranceSinceLastState;
    private bool _lastUtteranceWasFinal = true;
    private string _state = "idle";
    private long _clockStartMs;
    private (string Id, CancellationTokenSource Cts)? _pendingConfirm;
    private readonly Dictionary<string, ActionOutcome> _executed = new();
    private readonly List<AgentEvent> _held = new();

    public LiveSession(IAgentTransport transport, IDesktop desktop, ConfirmHandler confirm, Action<LiveEvent>? onEvent = null)
    {
        _transport = transport;
        _desktop = desktop;
        _confirm = confirm;
        _onEvent = onEvent ?? (_ => { });
    }

    public string State { get { lock (_lock) return _state; } }
    public bool UserHasControl { get { lock (_lock) return _userInControl; } }
    public bool IsRunning { get { lock (_lock) return _pump != null && !_stopped; } }
    public string? PendingConfirmId { get { lock (_lock) return _pendingConfirm?.Id; } }

    /// <summary>Milliseconds since the current utterance started (log timestamps).</summary>
    public ulong ElapsedMs { get { lock (_lock) return (ulong)Math.Max(0, _clock.ElapsedMilliseconds - _clockStartMs); } }

    public void Start()
    {
        lock (_lock)
        {
            if (_pump != null || _stopped) return;
            _forwarder = Task.Run(async () =>
            {
                try
                {
                    await foreach (var e in _transport.Events.ReadAllAsync(_stopCts.Token)) _inputs.Writer.TryWrite(new Input.Agent(e));
                }
                catch (OperationCanceledException) { }
                _inputs.Writer.TryWrite(new Input.AgentEnded());
            });
            _pump = Task.Run(RunPumpAsync);
        }
    }

    /// <summary>User speech or a typed command: <c>final=false</c> once when speech starts (warm-up), then the
    /// final text. A final utterance while acting is a correction and withdraws an open confirmation.</summary>
    public void Say(string text, bool isFinal)
    {
        lock (_lock)
        {
            if (_lastUtteranceWasFinal) _clockStartMs = _clock.ElapsedMilliseconds;
            _lastUtteranceWasFinal = isFinal;
            if (isFinal) _utteranceSinceLastState = true;
        }
        if (isFinal) WithdrawConfirm();
        _transport.Send(HostMessage.Utterance(text, isFinal));
    }

    /// <summary>Real input ("mouse", "keyboard") or Stop ("stop"). Arms the drop rule only while the core acts
    /// (or is about to): an idle core ignores user_activity and sends no state, so arming it then would drop the
    /// next command's actions.</summary>
    public void UserActivity(string kind)
    {
        lock (_lock)
        {
            if (_state == "acting" || _utteranceSinceLastState) _userInControl = true;
        }
        WithdrawConfirm();
        _transport.Send(HostMessage.UserActivity(kind));
    }

    /// <summary>Starts a new conversation (the core forgets its timeline).</summary>
    public void Reset()
    {
        lock (_lock) _executed.Clear();
        _transport.Send(HostMessage.Reset());
    }

    /// <summary>Ends the pump; nothing is executed after this returns. The agent process belongs to the caller.</summary>
    public async Task StopAsync()
    {
        WithdrawConfirm();
        Task?[] tasks;
        lock (_lock)
        {
            _stopped = true;
            tasks = new[] { _pump, _forwarder };
        }
        _stopCts.Cancel();
        _inputs.Writer.TryComplete();
        foreach (var t in tasks)
            if (t != null) try { await t.ConfigureAwait(false); } catch (OperationCanceledException) { }
    }

    private string? MustDrop
    {
        get
        {
            lock (_lock)
            {
                if (_stopped) return "stopped";
                return _userInControl ? PausedError : null;
            }
        }
    }

    private bool ConfirmPending { get { lock (_lock) return _pendingConfirm != null; } }

    private void WithdrawConfirm()
    {
        (string Id, CancellationTokenSource Cts)? withdrawn;
        lock (_lock)
        {
            withdrawn = _pendingConfirm;
            _pendingConfirm = null;
        }
        if (withdrawn is not { } w) return;
        w.Cts.Cancel();
        _onEvent(new LiveEvent.ConfirmWithdrawn(w.Id));
        _inputs.Writer.TryWrite(new Input.Drain());
    }

    private async Task RunPumpAsync()
    {
        await foreach (var input in _inputs.Reader.ReadAllAsync())
        {
            lock (_lock) if (_stopped) return;
            try
            {
                switch (input)
                {
                    case Input.Agent a:
                        await ReceiveAsync(a.Event).ConfigureAwait(false);
                        break;
                    case Input.ConfirmDone d:
                        bool current;
                        lock (_lock)
                        {
                            current = _pendingConfirm?.Id == d.Id;
                            if (current) _pendingConfirm = null;
                        }
                        if (!current) continue; // withdrawn meanwhile: never answered
                        _onEvent(new LiveEvent.ConfirmAnswered(d.Id, d.Approved));
                        // Approved: the core re-emits the gated action as a regular action.
                        _transport.Send(HostMessage.Confirm(d.Id, d.Approved));
                        await DrainHeldAsync().ConfigureAwait(false);
                        break;
                    case Input.Drain:
                        await DrainHeldAsync().ConfigureAwait(false);
                        break;
                    case Input.AgentEnded:
                        bool stopped;
                        lock (_lock) { _pump = null; stopped = _stopped; }
                        if (!stopped) _onEvent(new LiveEvent.AgentExited());
                        return;
                }
            }
            catch (InvalidOperationException ex)
            {
                // The agent's stdin is gone (it exited); the event stream ends right after.
                _onEvent(new LiveEvent.Log("warn", "send failed: " + ex.Message));
            }
            catch (IOException ex)
            {
                _onEvent(new LiveEvent.Log("warn", "send failed: " + ex.Message));
            }
        }
    }

    private async Task ReceiveAsync(AgentEvent e)
    {
        if (!ConfirmPending)
        {
            await HandleAsync(e).ConfigureAwait(false);
            return;
        }
        switch (e)
        {
            case AgentEvent.Action or AgentEvent.RequestObservation or AgentEvent.ConfirmRequest:
                _held.Add(e);
                break;
            case AgentEvent.State s when s.Value != "acting":
                // The goal ended or the user took over: the dialog is moot. Earlier events go first.
                WithdrawConfirm();
                await DrainHeldAsync().ConfigureAwait(false);
                await HandleAsync(e).ConfigureAwait(false);
                break;
            default:
                await HandleAsync(e).ConfigureAwait(false);
                break;
        }
    }

    private async Task DrainHeldAsync()
    {
        while (_held.Count > 0 && !ConfirmPending)
        {
            var next = _held[0];
            _held.RemoveAt(0);
            await HandleAsync(next).ConfigureAwait(false);
        }
    }

    private async Task HandleAsync(AgentEvent e)
    {
        switch (e)
        {
            case AgentEvent.Ready r:
                _onEvent(new LiveEvent.Ready(r.Model, r.BaseUrl));
                break;

            case AgentEvent.State s:
                lock (_lock)
                {
                    _state = s.Value;
                    _utteranceSinceLastState = false;
                    // The core has seen the takeover (or was not acting): later actions are new.
                    if (s.Value != "acting") _userInControl = false;
                }
                _onEvent(new LiveEvent.StateChanged(s.Value));
                break;

            case AgentEvent.RequestObservation ro:
            {
                var t0 = ElapsedMs;
                ulong? settled = null;
                if (ro.Settle) settled = await _desktop.WaitForSettleAsync(ro.MaxWaitMs ?? DefaultSettleMs, _stopCts.Token).ConfigureAwait(false);
                Observation obs;
                try { obs = await _desktop.ObserveAsync(_stopCts.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    obs = new Observation("(unavailable)", new List<Element>(), "observation failed: " + ex.Message);
                }
                obs.Seq = ro.Seq;
                obs.SettledMs = settled;
                _transport.Send(HostMessage.Observation(obs));
                _onEvent(new LiveEvent.Observed(ro.Seq, obs.App, obs.Ui.Count, obs.Regions?.Count, settled, t0, ElapsedMs - t0, obs.Note));
                break;
            }

            case AgentEvent.Action a:
            {
                if (MustDrop is { } reason)
                {
                    _onEvent(new LiveEvent.ActionDropped(a.Id, a.Step, a.Act, reason));
                    if (reason == "stopped") return;
                    _transport.Send(HostMessage.ActionResult(a.Id, false, reason));
                    return;
                }
                var outcome = await ExecuteAsync(a.Id, a.Step, a.Act).ConfigureAwait(false);
                lock (_lock) if (_stopped) return;
                _transport.Send(HostMessage.ActionResult(a.Id, outcome.Ok, outcome.Error));
                break;
            }

            case AgentEvent.ConfirmRequest c:
            {
                // Never put up a dialog for an action the user already took control from.
                if (MustDrop != null)
                {
                    _transport.Send(HostMessage.Confirm(c.Id, false));
                    _onEvent(new LiveEvent.ConfirmAnswered(c.Id, false));
                    return;
                }
                _onEvent(new LiveEvent.ConfirmRequested(c.Id, c.Act, c.Reason));
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopCts.Token);
                lock (_lock) _pendingConfirm = (c.Id, cts);
                _ = Task.Run(async () =>
                {
                    bool approved;
                    try { approved = await _confirm(c.Id, c.Act, c.Reason, cts.Token).ConfigureAwait(false); }
                    catch (Exception) { approved = false; } // a failed or cancelled dialog never approves
                    _inputs.Writer.TryWrite(new Input.ConfirmDone(c.Id, approved));
                });
                break;
            }

            case AgentEvent.MetricsEvent m: _onEvent(new LiveEvent.MetricsReported(m.M)); break;
            case AgentEvent.Log l: _onEvent(new LiveEvent.Log(l.Level, l.Message)); break;
            case AgentEvent.Finished f: _onEvent(new LiveEvent.Finished(f.Summary, f.Steps, f.Ok)); break;
            case AgentEvent.Error er: _onEvent(new LiveEvent.Error(er.Message)); break;
            case AgentEvent.Unknown u: _onEvent(new LiveEvent.UnknownMessage(u.Type)); break;
        }
    }

    private async Task<ActionOutcome> ExecuteAsync(string id, uint step, AgentAction action)
    {
        lock (_lock) if (_executed.TryGetValue(id, out var prior)) return prior;
        var t0 = ElapsedMs;
        ActionOutcome outcome;
        try
        {
            outcome = action.Kind switch
            {
                "wait" => await InterruptibleWaitAsync(action.Ms).ConfigureAwait(false),
                "done" or "ask" => ActionOutcome.Success, // terminal markers; the core ends the goal
                _ => await _desktop.PerformAsync(action, _stopCts.Token).ConfigureAwait(false),
            };
        }
        catch (OperationCanceledException) { outcome = ActionOutcome.Failure("stopped"); }
        catch (Exception ex) { outcome = ActionOutcome.Failure(ex.GetType().Name + ": " + ex.Message); }
        lock (_lock)
        {
            if (_executed.Count >= 10_000) _executed.Clear(); // bound a very long session
            _executed[id] = outcome;
        }
        _onEvent(new LiveEvent.ActionExecuted(id, step, action, outcome, t0, ElapsedMs - t0));
        return outcome;
    }

    /// <summary><c>wait</c> in short slices so a takeover or Stop ends it early.</summary>
    private async Task<ActionOutcome> InterruptibleWaitAsync(long ms)
    {
        var deadline = Stopwatch.StartNew();
        var total = Math.Clamp(ms, 0, 10_000);
        while (deadline.ElapsedMilliseconds < total)
        {
            if (MustDrop is { } reason) return ActionOutcome.Failure(reason);
            await Task.Delay((int)Math.Min(50, total - deadline.ElapsedMilliseconds)).ConfigureAwait(false);
        }
        return ActionOutcome.Success;
    }
}
