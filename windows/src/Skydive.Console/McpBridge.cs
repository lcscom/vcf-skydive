using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive.Console;

/// <summary>Where a running console tells local agents to reach it: %LOCALAPPDATA%\SkydiveVCF\agent-link.json
/// (this user's profile only), rewritten with a new token on every start and removed on exit.</summary>
public static class AgentLink
{
    public static string DefaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } la ? la : Path.GetTempPath(), "SkydiveVCF", "agent-link.json");

    public static string Write(string path, string url, string token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = new JsonObject { ["url"] = url, ["token"] = token, ["pid"] = Environment.ProcessId, ["started"] = DateTimeOffset.Now.ToString("o") }.ToJsonString();
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(tmp, path, overwrite: true);
        return path;
    }

    public static (string Url, string Token)? Read(string path)
    {
        try
        {
            var o = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            var pid = o["pid"]?.GetValue<int>() ?? 0;
            try { using var p = Process.GetProcessById(pid); } catch (ArgumentException) { return null; } // console exited without cleaning up
            return (o["url"]!.GetValue<string>(), o["token"]!.GetValue<string>());
        }
        catch (Exception) { return null; }
    }

    /// <summary>Removes the file if it is still ours (a newer console may have replaced it).</summary>
    public static void Remove(string path, string token)
    {
        try { if (File.ReadAllText(path).Contains(token, StringComparison.Ordinal)) File.Delete(path); } catch (Exception) { }
    }
}

/// <summary>
/// <c>SkydiveVcf.exe --mcp</c>: a Model Context Protocol server on stdio (newline-delimited JSON-RPC) that Claude
/// Code starts. It owns no screen: every tool call goes to the running console's agent API, so the operator's
/// rules (allowlists, read-only, change windows, tickets, plans, human approvals, audit) apply unchanged. There is
/// deliberately no tool that approves anything.
/// </summary>
public static class McpBridge
{
    public const string ProtocolVersion = "2025-06-18";
    private static readonly string[] Supported = { "2025-06-18", "2025-03-26", "2024-11-05" };

    private static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object", ["properties"] = properties,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray()),
            ["additionalProperties"] = false,
        },
    };

    private static JsonObject P(string type, string description) => new() { ["type"] = type, ["description"] = description };

    public static JsonArray Tools() => new()
    {
        Tool("skydive_status", "Is the Skydive VCF Console ready? Shows busy state, read-only mode, change window, change ticket, whether plans are required, what Claude Code may do (allow_changes, allow_plans), the open console and the allowlisted consoles. Changes nothing.", new JsonObject()),
        Tool("skydive_observe", "Read the console's current screen as text: elements with role, label and value (masked like the audit log). No images. Only while the console is idle.", new JsonObject()),
        Tool("skydive_run", "Hand ONE small UI step in the VCF/ANS web consoles (vSphere Client, VCF Operations, SDDC Manager, NSX, Avi) to the console and wait up to wait_seconds. kind=inspect is read-only (default). Any change: kind=plan (the console writes a plan read-only; a person approves it in the HUD, then it runs). kind=change only if skydive_status says allow_changes. Returns job_id, state, summary, verified and a 'next' hint.",
            new JsonObject
            {
                ["task"] = P("string", "One concrete step in plain words (Korean is fine), naming what is visible on screen."),
                ["kind"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("inspect", "plan", "change"), ["description"] = "inspect (default) | plan | change" },
                ["expected_text"] = P("string", "Text that appears on screen only if the step worked; the console checks the screen for it."),
                ["wait_seconds"] = P("integer", "How long this call waits (0-55, default 25). Use skydive_result to keep waiting."),
                ["timeout_seconds"] = P("integer", "Stop the job after this long (default 300; plans wait longer for a person)."),
                ["screenshot"] = P("boolean", "Ask for a screenshot of the result (only if the console allows it; off on internal networks by default)."),
            }, "task"),
        Tool("skydive_result", "Keep waiting for a job and get its state and result.",
            new JsonObject { ["job_id"] = P("string", "From skydive_run."), ["wait_seconds"] = P("integer", "0-55, default 30.") }, "job_id"),
        Tool("skydive_cancel", "Cancel a queued job or stop a running one.", new JsonObject { ["job_id"] = P("string", "From skydive_run.") }, "job_id"),
        Tool("skydive_jobs", "Recent jobs from Claude Code with their states.", new JsonObject()),
        Tool("skydive_report", "The session's change report (변경 작업 결과서, Markdown): commands, results, verification, approvals, plans, tickets.", new JsonObject()),
    };

    /// <summary>Talks to the console; replaceable in tests.</summary>
    public interface IConsoleApi
    {
        Task<(int Status, string Body)> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct);
    }

    private sealed class HttpConsoleApi : IConsoleApi
    {
        private readonly string _linkPath;
        private readonly HttpClient _http = new(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromSeconds(75) };
        public HttpConsoleApi(string linkPath) => _linkPath = linkPath;

        public async Task<(int, string)> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
        {
            if (AgentLink.Read(_linkPath) is not { } link)
                return (503, "{\"error\":\"Skydive VCF Console이 실행 중이 아니거나 Claude Code 연동이 꺼져 있습니다 (integrations.claudeCode.enabled). 운영자에게 콘솔을 켜 달라고 하세요.\"}");
            using var req = new HttpRequestMessage(method, link.Url + path);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Token);
            if (body != null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            try
            {
                using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
                return ((int)resp.StatusCode, await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            }
            catch (HttpRequestException ex) { return (503, new JsonObject { ["error"] = "콘솔에 연결할 수 없습니다: " + ex.Message }.ToJsonString()); }
        }
    }

    public static Task<int> RunAsync(Stream input, Stream output, string linkPath) => RunAsync(input, output, new HttpConsoleApi(linkPath));

    public static async Task<int> RunAsync(Stream input, Stream output, IConsoleApi api, CancellationToken ct = default)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        var writeLock = new SemaphoreSlim(1, 1);
        var running = new List<Task>();
        async Task Send(JsonNode msg)
        {
            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try { await writer.WriteLineAsync(msg.ToJsonString(Json)).ConfigureAwait(false); }
            finally { writeLock.Release(); }
        }
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject req;
            try { req = JsonNode.Parse(line)!.AsObject(); }
            catch (Exception) { await Send(Error(null, -32700, "parse error")).ConfigureAwait(false); continue; }
            // Tool calls can wait up to a minute: answer them concurrently so pings and cancels are not blocked.
            running.RemoveAll(t => t.IsCompleted);
            running.Add(Task.Run(async () =>
            {
                var resp = await HandleAsync(req, api, ct).ConfigureAwait(false);
                if (resp != null) await Send(resp).ConfigureAwait(false);
            }, ct));
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        return 0;
    }

    private static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private static JsonObject Ok(JsonNode? id, JsonNode result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    public static async Task<JsonObject?> HandleAsync(JsonObject req, IConsoleApi api, CancellationToken ct = default)
    {
        var id = req["id"];
        var method = req["method"]?.GetValue<string>() ?? "";
        if (id == null) return null; // notifications (initialized, cancelled): nothing to answer
        switch (method)
        {
            case "initialize":
                var asked = req["params"]?["protocolVersion"]?.GetValue<string>();
                return Ok(id, new JsonObject
                {
                    ["protocolVersion"] = asked != null && Supported.Contains(asked) ? asked : ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "skydive-vcf", ["title"] = "Skydive VCF Console", ["version"] = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0" },
                    ["instructions"] = "The hands for VMware VCF/ANS web consoles on this Windows PC. Do your own work with CLIs/APIs first, " +
                        "hand over one small UI step at a time with skydive_run, read verified results, and keep changes inside the bank's change control: " +
                        "kind=plan for changes, approvals happen only in the console's HUD (you cannot approve), never send secrets.",
                });
            case "ping":
                return Ok(id, new JsonObject());
            case "tools/list":
                return Ok(id, new JsonObject { ["tools"] = Tools() });
            case "tools/call":
                var name = req["params"]?["name"]?.GetValue<string>() ?? "";
                var args = req["params"]?["arguments"] as JsonObject ?? new JsonObject();
                return Ok(id, await CallAsync(name, args, api, ct).ConfigureAwait(false));
            default:
                return Error(id, -32601, "method not found: " + method);
        }
    }

    private static async Task<JsonObject> CallAsync(string name, JsonObject args, IConsoleApi api, CancellationToken ct)
    {
        string? S(string k) => args[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        int I(string k, int d) => args[k] is JsonValue v && (v.TryGetValue<int>(out var n) || (v.TryGetValue<string>(out var t) && int.TryParse(t, out n))) ? n : d;
        bool B(string k) => args[k] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        (int Status, string Body) r;
        switch (name)
        {
            case "skydive_status": r = await api.SendAsync(HttpMethod.Get, "/status", null, ct); break;
            case "skydive_observe": r = await api.SendAsync(HttpMethod.Get, "/observe", null, ct); break;
            case "skydive_jobs": r = await api.SendAsync(HttpMethod.Get, "/jobs", null, ct); break;
            case "skydive_report": r = await api.SendAsync(HttpMethod.Get, "/report", null, ct); break;
            case "skydive_run":
                if (string.IsNullOrWhiteSpace(S("task"))) return ToolError("task is required");
                r = await api.SendAsync(HttpMethod.Post, "/jobs", new JsonObject
                {
                    ["task"] = S("task"), ["kind"] = S("kind") ?? "inspect", ["expected_text"] = S("expected_text"),
                    ["wait_seconds"] = Math.Clamp(I("wait_seconds", 25), 0, 55), ["timeout_seconds"] = I("timeout_seconds", 0),
                    ["screenshot"] = B("screenshot"), ["client"] = "claude-code",
                }, ct);
                break;
            case "skydive_result":
                if (S("job_id") is not { Length: > 0 } jid) return ToolError("job_id is required");
                r = await api.SendAsync(HttpMethod.Get, $"/jobs/{Uri.EscapeDataString(jid)}?wait={Math.Clamp(I("wait_seconds", 30), 0, 55)}", null, ct);
                break;
            case "skydive_cancel":
                if (S("job_id") is not { Length: > 0 } cid) return ToolError("job_id is required");
                r = await api.SendAsync(HttpMethod.Post, $"/jobs/{Uri.EscapeDataString(cid)}/cancel", new JsonObject(), ct);
                break;
            default:
                return ToolError("unknown tool: " + name);
        }
        if (r.Status >= 400)
        {
            string msg;
            try { msg = JsonNode.Parse(r.Body)?["error"]?.GetValue<string>() ?? r.Body; } catch (Exception) { msg = r.Body; }
            return ToolError(msg);
        }
        var content = new JsonArray();
        if (name == "skydive_report") content.Add(new JsonObject { ["type"] = "text", ["text"] = r.Body });
        else
        {
            JsonNode? node;
            try { node = JsonNode.Parse(r.Body); } catch (Exception) { node = JsonValue.Create(r.Body); }
            if (node is JsonObject o && o["screenshot_jpeg_base64"]?.GetValue<string>() is { } img)
            {
                o.Remove("screenshot_jpeg_base64");
                content.Add(new JsonObject { ["type"] = "text", ["text"] = o.ToJsonString(Pretty) });
                content.Add(new JsonObject { ["type"] = "image", ["data"] = img, ["mimeType"] = "image/jpeg" });
            }
            else content.Add(new JsonObject { ["type"] = "text", ["text"] = node?.ToJsonString(Pretty) ?? "" });
        }
        return new JsonObject { ["content"] = content, ["isError"] = false };
    }

    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static JsonObject ToolError(string message) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = message }), ["isError"] = true,
    };

    // ------------------------------------------------------------------ --mcp-setup

    public static string SkillText()
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("claude/SKILL.md")!;
        return new StreamReader(s, Encoding.UTF8).ReadToEnd();
    }

    /// <summary>Installs the skydive-vcf skill for Claude Code and registers this executable as its MCP server
    /// (user scope). With <paramref name="printOnly"/> nothing is changed: the steps are printed.</summary>
    public static int Setup(string exePath, bool printOnly)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var skillDir = Path.Combine(home, ".claude", "skills", "skydive-vcf");
        var skillFile = Path.Combine(skillDir, "SKILL.md");
        var args = new[] { "mcp", "add", "--scope", "user", "skydive-vcf", "--", exePath, "--mcp" };
        var shown = "claude " + string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        System.Console.WriteLine("Skydive VCF Console — Claude Code 연동 설정");
        System.Console.WriteLine($"  1) 스킬: {skillFile}");
        System.Console.WriteLine($"  2) MCP 서버 등록: {shown}");
        System.Console.WriteLine("  3) 관리 설정(console.json)에서 integrations.claudeCode.enabled = true (관리자)");
        if (printOnly) return 0;
        Directory.CreateDirectory(skillDir);
        File.WriteAllText(skillFile, SkillText(), new UTF8Encoding(false));
        System.Console.WriteLine("  ✓ 스킬 설치됨");
        try
        {
            var psi = new ProcessStartInfo(OperatingSystem.IsWindows() ? "claude.cmd" : "claude") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit(30_000);
            var output = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
            System.Console.WriteLine(p.ExitCode == 0 ? "  ✓ MCP 서버 등록됨" : $"  ! 등록 실패 (exit {p.ExitCode}): {output}\n    직접 실행: {shown}");
            return p.ExitCode == 0 ? 0 : 1;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            System.Console.WriteLine($"  ! claude 명령을 찾지 못했습니다. Claude Code 설치 후 직접 실행: {shown}");
            return 1;
        }
    }
}
