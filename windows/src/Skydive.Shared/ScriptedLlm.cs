using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive;

/// <summary>A deterministic stand-in for the LLM that follows a written scenario, so a whole operation
/// (plan → approval → clicks on the real page → verification) can run end to end on a real desktop without a
/// model. It reads the same prompt the real model gets: the newest <c>&lt;said&gt;</c>, the screen rebuilt from
/// <c>&lt;screen&gt;</c> and <c>&lt;changes&gt;</c>, and the <c>&lt;results&gt;</c> of its previous actions; it finds
/// each step's element by role and label (never by a fixed id), waits while the page is still loading, retries a
/// failed step, and answers plan-mode requests with a plan. One action per turn, like a careful model.</summary>
public sealed class ScriptedLlm
{
    public sealed record Step(string Kind, string? Role = null, string? Label = null, string? Text = null, string? Keys = null,
        bool Irreversible = false, string? Summary = null, int Dy = 0, int Ms = 0, bool Exact = false, bool Optional = false,
        string? ContainerRole = null, string? ContainerLabel = null)
    {
        /// <summary>Scroll a container (a virtualized grid) until an element with this role and label exists.</summary>
        public static Step ScrollUntil(string role, string label, string containerRole, string containerLabel, int dy) =>
            new("scroll_until", role, label, Dy: dy, ContainerRole: containerRole, ContainerLabel: containerLabel);
        public static Step Click(string role, string label, bool irreversible = false, bool exact = false) => new("click", role, label, Irreversible: irreversible, Exact: exact);
        /// <summary>Click when present; skip when not (a dialog that may or may not appear).</summary>
        public static Step ClickIfPresent(string role, string label) => new("click", role, label, Optional: true);
        public static Step Type(string text) => new("type", Text: text);
        public static Step Key(string keys) => new("key", Keys: keys);
        public static Step Scroll(string? role, string? label, int dy) => new("scroll", role, label, Dy: dy);
        /// <summary>Wait (up to the limit) until an element with this role and label is on screen.</summary>
        public static Step WaitFor(string role, string label, bool exact = false) => new("wait_for", role, label, Exact: exact);
        /// <summary>Wait until no element with this label is on screen (a row deleted, a spinner gone).</summary>
        public static Step WaitGone(string? role, string label) => new("wait_gone", role, label);
        public static Step Done(string summary) => new("done", Summary: summary);
    }

    public sealed record Scenario(string Name, Func<string, bool> Matches, IReadOnlyList<Step> Steps);

    public sealed record UiElement(string Id, string Role, string Label, string? Value);

    private readonly object _lock = new();
    private readonly List<Scenario> _scenarios = new();
    private Func<string, string?>? _planner;
    private string? _said;
    private Scenario? _current;
    private int _index, _lastEmitted = -1, _retries, _waits, _resultsSeen, _scrolls;
    public int MaxWaits { get; set; } = 40;
    public int WaitMs { get; set; } = 400;
    public int MaxRetries { get; set; } = 3;
    /// <summary>Decisions, one line per turn (test reports show them when something goes wrong).</summary>
    public List<string> Trace { get; } = new();
    public int Calls { get; private set; }

    public ScriptedLlm Add(Scenario s) { _scenarios.Add(s); return this; }
    /// <summary>Plan-mode answer for a goal (null = "cannot plan").</summary>
    public ScriptedLlm Planner(Func<string, string?> plan) { _planner = plan; return this; }

    /// <summary>The model's reply (NDJSON action lines) to one chat-completions request body.</summary>
    public string Respond(JsonNode request)
    {
        lock (_lock)
        {
            Calls++;
            var text = RequestText(request);
            var said = LastSaid(text);
            if (said == null) return Line(Done("(no command)"));
            if (said != _said)
            {
                _said = said;
                _index = 0; _lastEmitted = -1; _retries = 0; _waits = 0; _scrolls = 0;
                _resultsSeen = Count(text, "<results>");
                if (said.Contains("[계획 모드", StringComparison.Ordinal))
                {
                    _current = null;
                    var goal = said[(said.IndexOf(']') + 1)..].Trim();
                    var plan = _planner?.Invoke(goal);
                    Log($"plan for \"{goal}\" -> {(plan == null ? "none" : "ok")}");
                    return Line(Done(plan ?? "이 작업의 계획을 세울 수 없습니다"));
                }
                _current = _scenarios.FirstOrDefault(s => s.Matches(said));
                Log($"said \"{Short(said)}\" -> scenario {_current?.Name ?? "(none)"}");
                if (_current == null) return Line(Done("이 명령에 맞는 시험 시나리오가 없습니다"));
            }
            if (_current == null) return Line(Done("완료"));

            // What happened to the previous action?
            int blocks = Count(text, "<results>");
            if (blocks > _resultsSeen)
            {
                _resultsSeen = blocks;
                var last = LastBlock(text, "<results>", "</results>") ?? "";
                if (last.Contains("(user declined", StringComparison.Ordinal))
                    return Line(Done("사용자가 거부해 중단했습니다"));
                if (last.Contains("-> FAILED", StringComparison.Ordinal) && _lastEmitted >= 0)
                {
                    if (++_retries > MaxRetries) return Line(Done($"단계 {_lastEmitted + 1} 실패: {Short(last, 200)}", ok: false));
                    Log($"step {_lastEmitted + 1} failed, retry {_retries}: {Short(last, 160)}");
                    _index = _lastEmitted;
                }
            }

            var ui = LiveUi(text);
            while (_index < _current.Steps.Count)
            {
                var step = _current.Steps[_index];
                switch (step.Kind)
                {
                    case "done":
                        _index++;
                        Log("done");
                        return Line(Done(step.Summary ?? "완료"));
                    case "wait_for":
                        if (Find(ui, step) != null) { _index++; _waits = 0; continue; }
                        return Wait(step);
                    case "wait_gone":
                        if (Find(ui, step) == null) { _index++; _waits = 0; continue; }
                        return Wait(step);
                    case "scroll_until":
                    {
                        if (Find(ui, step) != null) { _index++; _scrolls = 0; continue; }
                        var box = Find(ui, new Step("x", step.ContainerRole, step.ContainerLabel));
                        if (box == null) return Wait(step);
                        if (++_scrolls > MaxWaits) return Line(Done($"단계 {_index + 1}: 스크롤해도 {step.Role} \"{step.Label}\"이(가) 나오지 않았습니다", ok: false));
                        Log($"step {_index + 1}: scroll {box.Role} \"{Short(box.Label, 40)}\" dy={step.Dy} looking for \"{step.Label}\" ({_scrolls})");
                        return Line(new JsonObject { ["action"] = "scroll", ["target"] = box.Id, ["dy"] = step.Dy });
                    }
                    case "type":
                        return Emit(new JsonObject { ["action"] = "type", ["text"] = step.Text });
                    case "key":
                        return Emit(new JsonObject { ["action"] = "key", ["keys"] = step.Keys });
                    case "scroll":
                    {
                        var target = step.Label == null ? null : Find(ui, step);
                        var o = new JsonObject { ["action"] = "scroll", ["dy"] = step.Dy };
                        if (target != null) o["target"] = target.Id;
                        return Emit(o);
                    }
                    case "click":
                    {
                        var target = Find(ui, step);
                        if (target == null)
                        {
                            if (step.Optional) { Log($"step {_index + 1}: optional {step.Role} \"{step.Label}\" not there, skipped"); _index++; continue; }
                            return Wait(step);
                        }
                        var o = new JsonObject { ["action"] = "click", ["target"] = target.Id };
                        if (step.Irreversible) o["irreversible"] = true;
                        return Emit(o, target);
                    }
                    default:
                        throw new InvalidOperationException("unknown step " + step.Kind);
                }
            }
            return Line(Done("완료"));
        }
    }

    private string Emit(JsonObject action, UiElement? target = null)
    {
        _lastEmitted = _index;
        _index++;
        _waits = 0;
        Log($"step {_lastEmitted + 1}: {action.ToJsonString()}{(target != null ? $" ({target.Role} \"{Short(target.Label, 60)}\")" : "")}");
        return Line(action);
    }

    private string Wait(Step step)
    {
        if (++_waits > MaxWaits)
            return Line(Done($"단계 {_index + 1}: {step.Role} \"{step.Label}\"이(가) 화면에 나타나지 않았습니다", ok: false));
        if (_waits == 1 || _waits % 10 == 0) Log($"step {_index + 1}: waiting for {step.Kind} {step.Role} \"{step.Label}\" ({_waits})");
        return Line(new JsonObject { ["action"] = "wait", ["ms"] = WaitMs });
    }

    private static UiElement? Find(IReadOnlyList<UiElement> ui, Step s)
    {
        if (s.Label == null) return null;
        bool RoleOk(UiElement e) => s.Role == null || e.Role == s.Role;
        if (s.Label.Contains("&&", StringComparison.Ordinal))
        {
            // Every part somewhere in the label (a grid row: name and status in one label, any separator).
            var parts = s.Label.Split("&&", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return ui.FirstOrDefault(e => RoleOk(e) && parts.All(p => e.Label.Contains(p, StringComparison.OrdinalIgnoreCase)));
        }
        return ui.FirstOrDefault(e => RoleOk(e) && string.Equals(e.Label.Trim(), s.Label, StringComparison.OrdinalIgnoreCase))
            ?? (s.Exact ? null : ui.FirstOrDefault(e => RoleOk(e) && e.Label.Contains(s.Label, StringComparison.OrdinalIgnoreCase)));
    }

    private static JsonObject Done(string summary, bool ok = true) => new() { ["action"] = "done", ["summary"] = ok ? summary : "실패: " + summary };
    private static string Line(JsonNode n) => n.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }) + "\n";
    /// <summary>Also append every decision to this file as it happens (a run cut short still leaves its trail).</summary>
    public string? TraceFile { get; set; }
    private void Log(string s)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} #{Calls} {s}";
        Trace.Add(line);
        if (TraceFile != null) try { File.AppendAllText(TraceFile, line + "\n"); } catch (IOException) { }
    }
    private static string Short(string s, int n = 80) { s = s.Replace('\n', ' '); return s.Length <= n ? s : s[..n] + "…"; }
    private static int Count(string s, string needle) { int n = 0, i = 0; while ((i = s.IndexOf(needle, i, StringComparison.Ordinal)) >= 0) { n++; i += needle.Length; } return n; }

    // ------------------------------------------------------------------ reading the core's prompt (mock-llm/policy.rs)

    public static string RequestText(JsonNode request)
    {
        var sb = new StringBuilder();
        void Content(JsonNode? c)
        {
            if (c is JsonValue v && v.TryGetValue<string>(out var s)) sb.Append(s).Append('\n');
            else if (c is JsonArray a) foreach (var part in a) if (part?["text"] is JsonValue t && t.TryGetValue<string>(out var ts)) sb.Append(ts).Append('\n');
        }
        Content(request["system"]);
        if (request["messages"] is JsonArray msgs) foreach (var m in msgs) Content(m?["content"]);
        return sb.ToString();
    }

    public static string? LastSaid(string text)
    {
        int start = text.LastIndexOf("<said ", StringComparison.Ordinal);
        if (start < 0) return null;
        int open = text.IndexOf('>', start);
        int close = open < 0 ? -1 : text.IndexOf("</said>", open, StringComparison.Ordinal);
        return close < 0 ? null : System.Net.WebUtility.HtmlDecode(text[(open + 1)..close]);
    }

    private static string? LastBlock(string text, string open, string close)
    {
        int i = text.LastIndexOf(open, StringComparison.Ordinal);
        if (i < 0) return null;
        int j = text.IndexOf(close, i, StringComparison.Ordinal);
        return j < 0 ? text[(i + open.Length)..] : text[(i + open.Length)..j];
    }

    /// <summary>The current screen: the last full <c>&lt;screen&gt;</c> with every later <c>&lt;changes&gt;</c> applied.</summary>
    public static List<UiElement> LiveUi(string text)
    {
        var ui = new List<UiElement>();
        bool found = false;
        int pos = 0;
        while (true)
        {
            int s = text.IndexOf("<screen app=\"", pos, StringComparison.Ordinal);
            int c = text.IndexOf("<changes app=\"", pos, StringComparison.Ordinal);
            if (s < 0 && c < 0) break;
            bool full = c < 0 || (s >= 0 && s < c);
            int i = full ? s : c;
            int gt = text.IndexOf('>', i);
            var closeTag = full ? "</screen>" : "</changes>";
            int end = gt < 0 ? -1 : text.IndexOf(closeTag, gt, StringComparison.Ordinal);
            if (end < 0) break;
            var body = text[(gt + 1)..end];
            if (full)
            {
                try
                {
                    var arr = JsonNode.Parse(body) as JsonArray;
                    if (arr != null) { ui = arr.Select(Parse).Where(e => e != null).Select(e => e!).ToList(); found = true; }
                }
                catch (JsonException) { }
            }
            else if (found)
            {
                foreach (var raw in body.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.StartsWith("+ ", StringComparison.Ordinal) && TryParse(line[2..]) is { } add) ui.Add(add);
                    else if (line.StartsWith("~ ", StringComparison.Ordinal) && TryParse(line[2..]) is { } upd)
                    {
                        int k = ui.FindIndex(e => e.Id == upd.Id);
                        if (k >= 0) ui[k] = upd;
                    }
                    else if (line.StartsWith("- ", StringComparison.Ordinal))
                    {
                        var gone = line[2..].Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
                        ui.RemoveAll(e => gone.Contains(e.Id));
                    }
                }
            }
            pos = end + closeTag.Length;
        }
        return ui;
    }

    private static UiElement? TryParse(string json)
    {
        try { return Parse(JsonNode.Parse(json)); } catch (JsonException) { return null; }
    }

    private static UiElement? Parse(JsonNode? n) => n?["id"] is null ? null : new UiElement(
        n["id"]!.GetValue<string>(), n["role"]?.GetValue<string>() ?? "", n["label"]?.GetValue<string>() ?? "", n["value"]?.ToString());

    /// <summary>OpenAI chat-completions streaming frames for a reply (what the core's client reads).</summary>
    public static IEnumerable<string> SseFrames(string reply, string model = "scripted")
    {
        string Chunk(JsonObject delta, string? finish) => "data: " + new JsonObject
        {
            ["id"] = "chatcmpl-scripted", ["object"] = "chat.completion.chunk", ["created"] = 0, ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish }),
        }.ToJsonString() + "\n\n";
        yield return Chunk(new JsonObject { ["role"] = "assistant", ["content"] = "" }, null);
        for (int i = 0; i < reply.Length; i += 24) yield return Chunk(new JsonObject { ["content"] = reply.Substring(i, Math.Min(24, reply.Length - i)) }, null);
        yield return Chunk(new JsonObject(), "stop");
        yield return "data: [DONE]\n\n";
    }
}
