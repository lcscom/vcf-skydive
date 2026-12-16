using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive;

// Wire types of the host <-> core NDJSON bridge (docs/PROTOCOL.md, docs/LIVE.md §3).
// Hand-written JSON so field order and omission match the Rust core byte for byte.

/// <summary>Compact UI-tree node. In live mode the id is stable for as long as the host keeps it.</summary>
public sealed record Element(string Id, string Role, string Label = "", string? Value = null,
                             double[]? Frame = null, bool? Enabled = null);

public sealed record Crop(double[] Rect, string JpegB64);

public sealed class Observation
{
    public ulong Seq { get; set; }
    public string App { get; set; } = "";
    public List<Element> Ui { get; set; } = new();
    public string? ScreenshotPngB64 { get; set; }
    public string? Note { get; set; }
    /// <summary>Changed screen areas since the previous observation; null = unknown (no watcher), empty = nothing changed.</summary>
    public List<double[]>? Regions { get; set; }
    public List<Crop>? Crops { get; set; }
    public ulong? SettledMs { get; set; }

    public Observation() { }
    public Observation(string app, List<Element> ui, string? note = null)
    {
        App = app;
        Ui = ui;
        Note = note;
    }
}

/// <summary>One action from the model: <c>{"action":"click","target":"e3","irreversible":true}</c>.</summary>
public sealed class AgentAction
{
    public string Kind { get; }
    public string? Target { get; init; }
    public string? Text { get; init; }
    public string? Keys { get; init; }
    public int Dy { get; init; }
    public int? Dx { get; init; }
    public string? Name { get; init; }
    public long Ms { get; init; }
    public string? Summary { get; init; }
    public string? Question { get; init; }
    public bool Irreversible { get; init; }

    public AgentAction(string kind) => Kind = kind;

    public static AgentAction Click(string target) => new("click") { Target = target };
    public static AgentAction Type(string text) => new("type") { Text = text };
    public static AgentAction Key(string keys) => new("key") { Keys = keys };
    public static AgentAction OpenApp(string name) => new("open_app") { Name = name };

    public bool IsTerminal => Kind is "done" or "ask";

    public static AgentAction FromJson(JsonObject o)
    {
        string? S(string k) => o[k] is JsonValue v && v.TryGetValue(out string? s) ? s : null;
        long L(string k) => o[k] is JsonValue v && v.TryGetValue(out long n) ? n : 0;
        return new AgentAction(S("action") ?? "unknown")
        {
            Target = S("target"),
            Text = S("text"),
            Keys = S("keys"),
            Dy = (int)Math.Clamp(L("dy"), int.MinValue, int.MaxValue),
            Dx = o.ContainsKey("dx") ? (int)Math.Clamp(L("dx"), int.MinValue, int.MaxValue) : null,
            Name = S("name"),
            Ms = L("ms"),
            Summary = S("summary"),
            Question = S("question"),
            Irreversible = o["irreversible"] is JsonValue b && b.TryGetValue(out bool x) && x,
        };
    }

    public void Write(Utf8JsonWriter w)
    {
        w.WriteStartObject();
        w.WriteString("action", Kind);
        switch (Kind)
        {
            case "click": w.WriteString("target", Target ?? ""); break;
            case "type": w.WriteString("text", Text ?? ""); break;
            case "key": w.WriteString("keys", Keys ?? ""); break;
            case "scroll":
                if (Target != null) w.WriteString("target", Target);
                w.WriteNumber("dy", Dy);
                if (Dx is int dx) w.WriteNumber("dx", dx);
                break;
            case "open_app": w.WriteString("name", Name ?? ""); break;
            case "wait": w.WriteNumber("ms", Ms); break;
            case "done": w.WriteString("summary", Summary ?? ""); break;
            case "ask": w.WriteString("question", Question ?? ""); break;
        }
        if (Irreversible) w.WriteBoolean("irreversible", true);
        w.WriteEndObject();
    }

    public string ToJson() => Json.Write(Write);

    /// <summary>One line for logs and the HUD, e.g. <c>click e12</c>, <c>type (8 chars)</c>.</summary>
    public string Describe(bool showText = false) => Kind switch
    {
        "click" => $"click {Target}",
        "type" => showText ? $"type \"{Text}\"" : $"type ({Text?.Length ?? 0} chars{(Text?.EndsWith('\n') == true ? " + Enter" : "")})",
        "key" => $"key {Keys}",
        "scroll" => $"scroll {Target ?? "-"} dy={Dy}",
        "open_app" => $"open_app {Name}",
        "wait" => $"wait {Ms}ms",
        "done" => $"done: {Summary}",
        "ask" => $"ask: {Question}",
        _ => Kind,
    };
}

public sealed record ActionOutcome(bool Ok, string? Error = null)
{
    public static readonly ActionOutcome Success = new(true);
    public static ActionOutcome Failure(string error) => new(false, error);
}

public sealed record Metrics(uint Step, ulong TtftMs, ulong? FirstActionMs, ulong TotalMs, uint Actions);

/// <summary>Core -> host.</summary>
public abstract record AgentEvent
{
    public sealed record Ready(string Model, string BaseUrl) : AgentEvent;
    public sealed record RequestObservation(ulong Seq, bool Settle, ulong? MaxWaitMs) : AgentEvent;
    public sealed record Action(string Id, uint Step, AgentAction Act) : AgentEvent;
    public sealed record ConfirmRequest(string Id, AgentAction Act, string Reason) : AgentEvent;
    public sealed record MetricsEvent(Metrics M) : AgentEvent;
    public sealed record Log(string Level, string Message) : AgentEvent;
    public sealed record Finished(string Summary, uint Steps, bool Ok) : AgentEvent;
    public sealed record Error(string Message) : AgentEvent;
    public sealed record State(string Value) : AgentEvent;
    public sealed record Unknown(string Type) : AgentEvent;

    /// <summary>Parses one stdout line of the core; throws on malformed JSON.</summary>
    public static AgentEvent Parse(string line)
    {
        var o = JsonNode.Parse(line) as JsonObject ?? throw new FormatException("not a JSON object");
        string S(string k) => o[k] is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";
        ulong U(string k) => o[k] is JsonValue v && v.TryGetValue(out ulong n) ? n : 0;
        ulong? UO(string k) => o[k] is JsonValue v && v.TryGetValue(out ulong n) ? n : null;
        bool B(string k) => o[k] is JsonValue v && v.TryGetValue(out bool b) && b;
        AgentAction A() => o["action"] is JsonObject a ? AgentAction.FromJson(a) : throw new FormatException("action missing");
        return S("type") switch
        {
            "ready" => new Ready(S("model"), S("base_url")),
            "request_observation" => new RequestObservation(U("seq"), B("settle"), UO("max_wait_ms")),
            "action" => new Action(S("id"), (uint)U("step"), A()),
            "confirm_request" => new ConfirmRequest(S("id"), A(), S("reason")),
            "metrics" => new MetricsEvent(new Metrics((uint)U("step"), U("ttft_ms"), UO("first_action_ms"), U("total_ms"), (uint)U("actions"))),
            "log" => new Log(S("level"), S("message")),
            "finished" => new Finished(S("summary"), (uint)U("steps"), B("ok")),
            "error" => new Error(S("message")),
            "state" => new State(S("state")),
            var t => new Unknown(t),
        };
    }
}

/// <summary>Host -> core messages, one JSON line each (no trailing newline).</summary>
public static class HostMessage
{
    public static string Start(string task) => Json.Write(w => { w.WriteStartObject(); w.WriteString("type", "start"); w.WriteString("task", task); w.WriteEndObject(); });
    public static string Interrupt(string text) => Json.Write(w => { w.WriteStartObject(); w.WriteString("type", "interrupt"); w.WriteString("text", text); w.WriteEndObject(); });
    public static string Utterance(string text, bool isFinal) => Json.Write(w => { w.WriteStartObject(); w.WriteString("type", "utterance"); w.WriteString("text", text); w.WriteBoolean("final", isFinal); w.WriteEndObject(); });
    public static string UserActivity(string kind) => Json.Write(w => { w.WriteStartObject(); w.WriteString("type", "user_activity"); w.WriteString("kind", kind); w.WriteEndObject(); });
    public static string Confirm(string id, bool approved) => Json.Write(w => { w.WriteStartObject(); w.WriteString("type", "confirm"); w.WriteString("id", id); w.WriteBoolean("approved", approved); w.WriteEndObject(); });
    public static string Reset() => "{\"type\":\"reset\"}";
    public static string Shutdown() => "{\"type\":\"shutdown\"}";

    public static string ActionResult(string id, bool ok, string? error) => Json.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "action_result");
        w.WriteString("id", id);
        w.WriteBoolean("ok", ok);
        if (error != null) w.WriteString("error", error);
        w.WriteEndObject();
    });

    public static string Observation(Observation obs) => Json.Write(w =>
    {
        w.WriteStartObject();
        w.WriteString("type", "observation");
        w.WriteNumber("seq", obs.Seq);
        w.WriteString("app", obs.App);
        w.WriteStartArray("ui");
        foreach (var e in obs.Ui) Json.WriteElement(w, e);
        w.WriteEndArray();
        if (obs.ScreenshotPngB64 != null) w.WriteString("screenshot_png_b64", obs.ScreenshotPngB64);
        if (!string.IsNullOrEmpty(obs.Note)) w.WriteString("note", obs.Note);
        if (obs.Regions != null)
        {
            w.WriteStartArray("regions");
            foreach (var r in obs.Regions) Json.WriteNumbers(w, r);
            w.WriteEndArray();
        }
        if (obs.Crops != null)
        {
            w.WriteStartArray("crops");
            foreach (var c in obs.Crops)
            {
                w.WriteStartObject();
                w.WritePropertyName("rect");
                Json.WriteNumbers(w, c.Rect);
                w.WriteString("jpeg_b64", c.JpegB64);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        if (obs.SettledMs is ulong s) w.WriteNumber("settled_ms", s);
        w.WriteEndObject();
    });
}

public static class Json
{
    /// <summary>Keeps non-ASCII text (Hangul) readable; the core escapes markup itself.</summary>
    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Indented = false,
    };

    public static string Write(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, WriterOptions)) body(w);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static void WriteElement(Utf8JsonWriter w, Element e)
    {
        w.WriteStartObject();
        w.WriteString("id", e.Id);
        w.WriteString("role", e.Role);
        w.WriteString("label", e.Label);
        if (e.Value != null) w.WriteString("value", e.Value);
        if (e.Frame != null) { w.WritePropertyName("frame"); WriteNumbers(w, e.Frame); }
        if (e.Enabled is bool b) w.WriteBoolean("enabled", b);
        w.WriteEndObject();
    }

    public static void WriteNumbers(Utf8JsonWriter w, IEnumerable<double> xs)
    {
        w.WriteStartArray();
        foreach (var x in xs)
        {
            // Whole numbers as integers ("12", not "12.0"): shorter prompts, same meaning.
            if (Math.Abs(x - Math.Round(x)) < 1e-9 && Math.Abs(x) < 1e15) w.WriteNumberValue((long)Math.Round(x));
            else w.WriteNumberValue(Math.Round(x, 1));
        }
        w.WriteEndArray();
    }
}
