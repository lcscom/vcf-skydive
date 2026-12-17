using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;
using Skydive;
using Skydive.Console;
using Skydive.Policy;

// Skydive VCF Console — entry point.
//   SkydiveVcf.exe                     normal start (Windows): agent + HUD window
//   SkydiveVcf.exe --sim               simulated desktop (any OS; demo and tests)
//   SkydiveVcf.exe --config <file>     explicit console.json
//   SkydiveVcf.exe --no-hud            do not open the HUD window (prints its URL to the log)
//   SkydiveVcf.exe --port <n>          fixed loopback port for the HUD
//   SkydiveVcf.exe --verify-audit <f>  check an audit file's hash chain and exit (0 = intact)
//   SkydiveVcf.exe --check-config      validate the config (and LLM DNS) and exit
//   SkydiveVcf.exe --verify-evidence <zip>  check an evidence package offline and exit (0 = intact)
//   SkydiveVcf.exe --mcp               MCP server on stdio for Claude Code (bridges to the running console)
//   SkydiveVcf.exe --mcp-setup         register --mcp with Claude Code and install the skydive-vcf skill
//   SkydiveVcf.exe --apply-config <payload> --sha256 <h> --target <console.json> --result <file>
//                                      write settings saved in the settings screen (run elevated by the console via UAC)

var argv = args.ToList();
string? Arg(string name) { int i = argv.IndexOf(name); return i >= 0 && i + 1 < argv.Count ? argv[i + 1] : null; }
bool Flag(string name) => argv.Contains(name);

var baseDir = AppContext.BaseDirectory;
var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } la ? la : Path.GetTempPath(), "SkydiveVCF", "logs");
Directory.CreateDirectory(logDir);
var logFile = new FileLog(Path.Combine(logDir, "console.log"));
void Log(string s) => logFile!.Write(s);

if (Arg("--verify-audit") is { } auditPath)
{
    // A folder: every day file in order, the links between days and every screenshot's hash.
    if (Directory.Exists(auditPath))
    {
        var results = AuditLog.VerifyDirectory(auditPath);
        foreach (var r in results)
            Console.WriteLine(r.Ok ? $"OK      {Path.GetFileName(r.File)}: {r.Lines} lines, {r.Shots} screenshots" : $"FAILED  {Path.GetFileName(r.File)}: {r.Problem}");
        bool all = results.Count > 0 && results.All(r => r.Ok);
        Console.WriteLine(all ? $"OK: {results.Count} day files, chain intact across days" : results.Count == 0 ? "no audit files" : "FAILED");
        return all ? 0 : 1;
    }
    var (ok, lines, problem) = AuditLog.Verify(auditPath);
    Console.WriteLine(ok ? $"OK: {lines} lines, hash chain intact" : $"FAILED after {lines} lines: {problem}");
    return ok ? 0 : 1;
}

if (Flag("--mcp")) return await McpBridge.RunAsync(System.Console.OpenStandardInput(), System.Console.OpenStandardOutput(), AgentLink.DefaultPath());
if (Flag("--mcp-setup")) return McpBridge.Setup(Path.Combine(baseDir, OperatingSystem.IsWindows() ? "SkydiveVcf.exe" : "SkydiveVcf"), Flag("--print-only"));

if (Arg("--verify-evidence") is { } evidencePath)
{
    try
    {
        var chk = Evidence.Verify(evidencePath);
        foreach (var f in chk.Facts) Console.WriteLine("  " + f);
        foreach (var prob in chk.Problems) Console.WriteLine("FAILED  " + prob);
        Console.WriteLine(chk.Ok ? "OK: evidence package intact" : $"FAILED: {chk.Problems.Count} problem(s)");
        return chk.Ok ? 0 : 1;
    }
    catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException or NullReferenceException or InvalidOperationException)
    {
        Console.WriteLine("FAILED: not a readable evidence package: " + ex.Message);
        return 1;
    }
}

if (Arg("--apply-config") is { } payloadPath)
{
    // Elevated half of "저장" in the settings screen: the console wrote the payload and its hash, an administrator
    // approved the UAC prompt; check the hash (what was shown is what gets written), check the content, write.
    var resultPath = Arg("--result");
    void Result(bool ok, string message, List<string>? changes = null)
    {
        if (resultPath == null) return;
        try { File.WriteAllText(resultPath, new JsonObject { ["ok"] = ok, ["message"] = message, ["changes"] = new JsonArray((changes ?? new()).Select(c => (JsonNode)c).ToArray()) }.ToJsonString()); }
        catch (Exception) { }
    }
    try
    {
        var target = Path.GetFullPath(Arg("--target") ?? "");
        if (!string.Equals(Path.GetFileName(target), "console.json", StringComparison.OrdinalIgnoreCase)
            || !(ConsoleConfig.CandidatePaths(baseDir).Any(c => string.Equals(Path.GetFullPath(c), target, StringComparison.OrdinalIgnoreCase)) || File.Exists(target)))
        {
            Result(false, "저장 대상이 console.json이 아닙니다: " + target);
            return 2;
        }
        var payload = File.ReadAllBytes(payloadPath);
        if (!string.Equals(ConfigEditor.Sha256(payload), Arg("--sha256"), StringComparison.OrdinalIgnoreCase))
        {
            Result(false, "저장할 설정이 승인 후에 바뀌었습니다 (해시 불일치) — 다시 저장하세요");
            return 2;
        }
        var changes = ConfigEditor.Apply(payload, target, baseDir);
        Log($"config written by elevated apply: {target} ({changes.Count} changes)");
        Result(true, "저장했습니다", changes);
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
    {
        Result(false, ex.Message);
        return 1;
    }
}

// A restart from the settings screen: wait for the previous console to let go of its single-instance lock.
if (int.TryParse(Arg("--wait-pid"), out var waitPid))
{
    try { using var prev = Process.GetProcessById(waitPid); prev.WaitForExit(20_000); }
    catch (ArgumentException) { }
    catch (InvalidOperationException) { }
}

if (Flag("--selftest"))
{
    // Real-machine check without an LLM (see SelfTest.cs): exit code = failed checks.
    if (!OperatingSystem.IsWindows()) { Console.WriteLine("--selftest runs on Windows only"); return 2; }
    WindowsPlatform.EnableDpiAwareness();
    ConsoleConfig stCfg;
    try { stCfg = ConsoleConfig.LoadDefault(baseDir, Arg("--config")); }
    catch (Exception) { stCfg = new ConsoleConfig(); }
    var outDir = Arg("--selftest-out") ?? Path.Combine(Path.GetFullPath(Path.Combine(logDir, "..")), "selftest", DateTime.Now.ToString("yyyyMMdd-HHmmss"));
    var failedChecks = await new SelfTest(stCfg, outDir, s => { Log(s); Console.WriteLine(s); }).RunAsync(baseDir);
    Console.WriteLine($"{(failedChecks == 0 ? "PASS" : $"FAILED {failedChecks}")} — {Path.Combine(outDir, "report.html")}");
    return failedChecks;
}

bool sim = Flag("--sim") || !OperatingSystem.IsWindows();
if (OperatingSystem.IsWindows()) WindowsPlatform.EnableDpiAwareness();

// A windowed app has no console: anything that kills it must be shown, not only logged.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    var msg = e.ExceptionObject?.ToString() ?? "unknown error";
    try { Log("FATAL " + msg); } catch (Exception) { }
    if (OperatingSystem.IsWindows() && !sim)
        WindowsPlatform.Alert($"콘솔이 예기치 않게 종료됩니다.\n\n{(e.ExceptionObject as Exception)?.Message}\n\n로그: {Path.Combine(logDir, "console.log")}");
};

// One console per user session.
using var instance = new Mutex(true, $@"Local\SkydiveVCF-{Environment.UserName}", out var firstInstance);
if (!firstInstance && !Flag("--check-config"))
{
    if (!OperatingSystem.IsWindows() || WindowsPlatform.BringExistingHudToFront()) return 0;
    // The other console runs without a HUD window (its HUD failed to open or was closed by force): offer to replace it.
    var me = Environment.ProcessId;
    var others = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "SkydiveVcf"))
        .Where(o => o.Id != me && o.SessionId == Process.GetCurrentProcess().SessionId).ToList();
    if (WindowsPlatform.Alert($"이미 실행 중인 콘솔(PID {string.Join(", ", others.Select(o => o.Id))})이 창 없이 남아 있습니다.\n종료하고 새로 시작할까요?", yesNo: true, error: false))
    {
        foreach (var o in others) { try { o.Kill(entireProcessTree: true); o.WaitForExit(5000); } catch (Exception) { } }
        if (Environment.ProcessPath is { } self) Process.Start(new ProcessStartInfo(self) { UseShellExecute = false });
    }
    return 0;
}

ConsoleConfig cfg;
var configErrors = new List<string>();
var configWarnings = new List<string>();
try
{
    cfg = ConsoleConfig.LoadDefault(baseDir, Arg("--config"));
    (configErrors, configWarnings) = cfg.Validate(baseDir);
}
catch (Exception ex)
{
    cfg = new ConsoleConfig();
    configErrors.Add("console.json을 읽을 수 없습니다: " + ex.Message);
}
Log($"start v{Assembly.GetExecutingAssembly().GetName().Version} sim={sim} config={cfg.SourcePath ?? "-"} errors={configErrors.Count}");
foreach (var e in configErrors) Log("config error: " + e);

if (Flag("--check-config"))
{
    if (await cfg.CheckLlmEndpointAsync() is { } dns) configErrors.Add(dns);
    foreach (var e in configErrors) Console.WriteLine("ERROR   " + e);
    foreach (var w in configWarnings) Console.WriteLine("WARNING " + w);
    Console.WriteLine(configErrors.Count == 0 ? $"OK: {cfg.SourcePath}" : "config has errors");
    return configErrors.Count == 0 ? 0 : 1;
}

// Audit trail: the managed directory, or the user's profile if it is not writable.
AuditLog? audit = null;
if (cfg.Audit.Enabled)
{
    foreach (var dir in new[] { ConsoleConfig.ResolvePath(cfg.Audit.Dir, baseDir), Path.Combine(logDir, "..", "audit") })
    {
        try
        {
            audit = new AuditLog(Path.GetFullPath(dir));
            // The config's hash makes every change to the managed settings visible in the trail.
            string? cfgSha = cfg.SourcePath != null && File.Exists(cfg.SourcePath) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(cfg.SourcePath))).ToLowerInvariant() : null;
            if (audit.Write("console_start", ("version", Assembly.GetExecutingAssembly().GetName().Version?.ToString()), ("sim", sim), ("config", cfg.SourcePath), ("configSha256", cfgSha), ("pointer", cfg.Ui.SystemCursor ? "system" : "agent"))) break;
            audit.Dispose();
            audit = null;
        }
        catch (Exception) { audit = null; }
        configWarnings.Add($"감사 로그 폴더에 쓸 수 없습니다: {dir}");
    }
    if (audit == null) configErrors.Add("감사 로그를 기록할 수 없어 에이전트를 시작하지 않습니다 (audit.dir 권한 확인)");
}

// Desktop: UI Automation on Windows, the simulator elsewhere or with --sim.
IPlatform platform = !sim && OperatingSystem.IsWindows() ? new WindowsPlatform(cfg) : new SimPlatform();
configWarnings.AddRange(platform.Warnings);

string agentPath = Environment.GetEnvironmentVariable("SKYDIVE_AGENT_PATH") is { Length: > 0 } envAgent && sim
    ? envAgent
    : Path.Combine(baseDir, OperatingSystem.IsWindows() ? "skydive-agent.exe" : "skydive-agent");

string? ReadKey() => platform.ReadKey(cfg.Llm.CredentialTarget);

var host = new ConsoleHost(cfg, baseDir, platform.Desktop, audit, ReadKey, agentPath, Log);
host.Errors.AddRange(configErrors);
host.Warnings.AddRange(configWarnings);
host.TargetInfo = _ => platform.TargetInfo();
if (!platform.IsSimulator) host.VerifyApprover = (caption, message, group) => platform.VerifyApprover(caption, message, group);
if (cfg.Operations.ApproverAuth == "windows" && platform.IsSimulator)
    host.Warnings.Add("시뮬레이터에서는 2차 승인자 Windows 인증을 쓸 수 없어 입력한 ID로 기록합니다");

// The managed config decides the LLM endpoint, the allowlists and the approval rules: ordinary users must not
// be able to change it. A config next to the executable (portable / test use) only warns.
if (cfg.SourcePath != null && !platform.IsSimulator)
{
    var writable = platform.ConfigWritableBy(cfg.SourcePath);
    var managed = cfg.SourcePath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), StringComparison.OrdinalIgnoreCase);
    foreach (var w in writable)
        (managed ? host.Errors : host.Warnings).Add($"설정 파일을 일반 사용자가 바꿀 수 있습니다 — {w} (install.ps1이 권한을 바로잡습니다)");
}
platform.Wire(host);

// Real-time copy of the audit trail to the SIEM.
SyslogForwarder? syslog = null;
if (audit != null && !string.IsNullOrWhiteSpace(cfg.Audit.Syslog))
{
    try
    {
        syslog = new SyslogForwarder(cfg.Audit.Syslog);
        audit.Forward = syslog.Enqueue;
        Log("audit → syslog " + syslog.Target);
    }
    catch (ArgumentException ex) { host.Errors.Add(ex.Message); }
}
host.History = new CommandHistory(Path.GetFullPath(Path.Combine(logDir, "..", "history.json")));

// Screenshot trail: a picture of every step, in the audit folder unless configured elsewhere.
if (cfg.Recording.Enabled && audit != null && platform.CreateCapture(cfg) is { } capture)
{
    var shotsRoot = string.IsNullOrWhiteSpace(cfg.Recording.Dir) ? Path.Combine(audit.Directory, "shots") : ConsoleConfig.ResolvePath(cfg.Recording.Dir, baseDir);
    try
    {
        host.Recorder = new ShotRecorder(shotsRoot, audit.SessionId, capture, audit,
            new ShotRecorder.Options(Math.Clamp(cfg.Recording.MaxWidth, 640, 3840), Math.Clamp(cfg.Recording.Quality, 20, 95)));
        Log("screenshots → " + host.Recorder.SessionDir);
    }
    catch (Exception ex) { host.Warnings.Add("스크린샷 폴더를 만들 수 없습니다: " + ex.Message); }
}

// Jobs from Claude Code (MCP bridge, skydive-tandem model). Off unless the managed config turns it on.
JobManager? jobs = cfg.Integrations.ClaudeCode.Enabled ? new JobManager(host, cfg, audit) : null;
var agentToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

var exit = new TaskCompletionSource();
int restartRequested = 0;
void RestartConsole()
{
    // Settings are read once at start-up: a saved config takes effect in a fresh console.
    if (Interlocked.Exchange(ref restartRequested, 1) == 1 || Environment.ProcessPath is not { } self) return;
    var psi = new ProcessStartInfo(self) { UseShellExecute = false };
    for (int i = 0; i < args.Length; i++)
    {
        if (args[i] == "--wait-pid") { i++; continue; }
        psi.ArgumentList.Add(args[i]);
    }
    psi.ArgumentList.Add("--wait-pid");
    psi.ArgumentList.Add(Environment.ProcessId.ToString());
    Log("restart after settings change");
    try { using var _ = Process.Start(psi); }
    catch (Exception ex) { Log("restart failed: " + ex.Message); return; }
    platform!.CloseWindows();
    exit!.TrySetResult();
}

// ---------------------------------------------------------------- HUD web server (loopback only)
var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
int port = int.TryParse(Arg("--port"), out var p) ? p : cfg.Ui.Port;
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = baseDir, Args = Array.Empty<string>() });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k =>
{
    k.Listen(IPAddress.Loopback, port);
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 25 * 1024 * 1024; // voice clips
});
var app = builder.Build();
string origin = "";

IResult Resource(string name, string type)
{
    using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("wwwroot/" + name);
    if (s == null) return Results.NotFound();
    using var ms = new MemoryStream();
    s.CopyTo(ms);
    return Results.Bytes(ms.ToArray(), type);
}

void ConfigureApp(WebApplication app)
{
    // Every API call: the per-launch token, a loopback Host header (DNS rebinding) and no foreign Origin (CSRF).
    app.Use(async (ctx, next) =>
    {
        var req = ctx.Request;
        var hostHeader = req.Host.Host;
        if (hostHeader is not ("127.0.0.1" or "localhost"))
        {
            ctx.Response.StatusCode = 421;
            return;
        }
        if (req.Path.StartsWithSegments("/agent-api"))
        {
            // Other agents on this PC (the MCP bridge): their own bearer token, never a browser (no Origin at all).
            var auth = req.Headers.Authorization.FirstOrDefault() ?? "";
            var given = auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..] : "";
            if (jobs == null) { ctx.Response.StatusCode = 404; return; }
            if (req.Headers.Origin.Count > 0) { ctx.Response.StatusCode = 403; return; }
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(given), Encoding.ASCII.GetBytes(agentToken))) { ctx.Response.StatusCode = 401; return; }
        }
        else if (req.Path.StartsWithSegments("/api"))
        {
            var t = req.Headers["X-Skydive-Token"].FirstOrDefault() ?? req.Query["t"].FirstOrDefault();
            if (t == null || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(t), Encoding.ASCII.GetBytes(token)))
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            var o = req.Headers.Origin.FirstOrDefault();
            if (o != null && o != origin && o != origin.Replace("127.0.0.1", "localhost"))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
        }
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; media-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'";
        await next();
    });

    app.MapGet("/", () => Resource("index.html", "text/html; charset=utf-8"));
    app.MapGet("/app.js", () => Resource("app.js", "text/javascript; charset=utf-8"));
    app.MapGet("/app.css", () => Resource("app.css", "text/css; charset=utf-8"));
    app.MapGet("/icon.svg", () => Resource("icon.svg", "image/svg+xml"));
    app.MapGet("/settings", () => Resource("settings.html", "text/html; charset=utf-8"));
    app.MapGet("/settings.js", () => Resource("settings.js", "text/javascript; charset=utf-8"));
    app.MapGet("/settings.css", () => Resource("settings.css", "text/css; charset=utf-8"));

    app.MapGet("/api/status", () =>
    {
        var allow = cfg.BrowserAllowlist();
        return Results.Json(new
        {
            version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3),
            sim,
            state = host.AgentState,
            model = host.Model ?? cfg.Llm.Model,
            llm = ConsoleHost.HostOf(cfg.Llm.BaseUrl),
            keyPresent = host.KeyPresent,
            stt = !string.IsNullOrEmpty(cfg.Stt.BaseUrl),
            supervised = cfg.Ui.ConfirmEveryAction,
            hotkey = cfg.Ui.Hotkey,
            config = cfg.SourcePath,
            auditDir = audit?.Directory,
            auditFile = audit?.CurrentFile,
            allowedHosts = allow.Patterns,
            hooks = platform.HooksInstalled,
            pointer = cfg.Ui.SystemCursor ? "system" : "agent",
            screenWatch = platform.ScreenWatchRunning,
        recording = host.Recorder?.SessionDir,
        readOnly = host.ReadOnly,
        changeWindowOpen = host.ChangeWindowOpen,
        changeWindow = host.ChangeWindowText,
        ticket = host.Ticket,
        execMode = host.ExecMode,
        loginRequired = host.LoginRequired,
        ticketRequired = cfg.Operations.ChangeTicket.Required,
        ticketLabel = cfg.Operations.ChangeTicket.Label,
        requirePlan = cfg.Operations.RequirePlan,
        claudeCode = jobs == null ? null : new { enabled = true, allowChanges = cfg.Integrations.ClaudeCode.AllowChanges, screenshots = cfg.Integrations.ClaudeCode.Screenshots, lastCall = jobs.LastClientCall?.ToString("HH:mm:ss"), current = jobs.Current?.Id },
        pendingPlan = host.PendingPlan is { } pp ? new { pp.Id, pp.Goal, text = host.Redact(pp.Text), pp.Steps, pp.Sha256 } : null,
        requireReason = cfg.Operations.RequireApprovalReason,
        approverAuth = host.ApproverVerifiedByWindows ? "windows" : "id",
        approverGroup = cfg.Operations.ApproverGroup,
        goalTimeoutSec = cfg.Operations.GoalTimeoutSec,
        maxActions = cfg.Operations.MaxActionsPerGoal,
        queue = host.Queue,
        queuePaused = host.QueuePaused,
        syslog = syslog == null ? null : new { target = syslog.Target, sent = syslog.Sent, failed = syslog.Failed, error = syslog.LastError },
        user = Environment.UserName,
            errors = host.Errors,
            warnings = host.Warnings,
            endpoints = cfg.Endpoints.Select((e, i) => new { i, e.Name, e.Kind, host = Uri.TryCreate(e.Url, UriKind.Absolute, out var u) ? u.Host : e.Url }),
            runbooks = cfg.Runbooks.Select((r, i) => new { i, r.Name, r.Category, r.Text, r.ReadOnly, r.Steps }),
        });
    });

    app.MapGet("/api/shot", (HttpRequest r) =>
    {
        var name = r.Query["name"].FirstOrDefault() ?? "";
        return host.Recorder?.PathOf(name) is { } path ? Results.File(path, "image/jpeg") : Results.NotFound();
    });
    app.MapGet("/api/timeline", async () =>
    {
        var html = await host.TimelineHtmlAsync(n => $"/api/shot?name={Uri.EscapeDataString(n)}&t={token}");
        return html == null ? Results.NotFound(new { error = "스크린샷 기록이 꺼져 있습니다" }) : Results.Content(html, "text/html; charset=utf-8");
    });
    app.MapPost("/api/timeline/open", async () =>
    {
        if (host.Recorder is not { } rec) return Results.NotFound(new { error = "스크린샷 기록이 꺼져 있습니다" });
        await host.WriteTimelineFileAsync();
        var file = Path.Combine(rec.SessionDir, "timeline.html");
        try { platform.OpenFile(file); } catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        return Results.Json(new { file });
    });

    app.MapGet("/api/events", async (HttpContext ctx) =>
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        var (reader, unsubscribe) = host.Subscribe();
        try
        {
            await ctx.Response.WriteAsync(": connected\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            while (!ctx.RequestAborted.IsCancellationRequested)
            {
                var read = reader.WaitToReadAsync(ctx.RequestAborted).AsTask();
                if (await Task.WhenAny(read, Task.Delay(15_000, ctx.RequestAborted)) != read)
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ctx.RequestAborted);
                    await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
                    continue;
                }
                if (!await read) break;
                while (reader.TryRead(out var line)) await ctx.Response.WriteAsync("data: " + line + "\n\n", ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException) { }
        finally { unsubscribe(); }
    });

    static async Task<JsonObject> Body(HttpRequest r)
    {
        try { return JsonNode.Parse(await new StreamReader(r.Body).ReadToEndAsync()) as JsonObject ?? new JsonObject(); }
        catch (Exception) { return new JsonObject(); }
    }

    app.MapPost("/api/say", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var err = host.Say(b["text"]?.GetValue<string>() ?? "");
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/queue", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var err = host.Enqueue(b["text"]?.GetValue<string>() ?? "");
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/queue/clear", () => { host.ClearQueue(); return Results.Ok(); });
    app.MapPost("/api/queue/resume", () => { host.ResumeQueue(); return Results.Ok(); });
    app.MapPost("/api/queue/remove", async (HttpRequest r) => { host.RemoveQueued((await Body(r))["index"]?.GetValue<int>() ?? -1); return Results.Ok(); });
    app.MapPost("/api/mode", async (HttpRequest r) =>
    {
        var b = await Body(r);
        host.SetReadOnly(b["readOnly"]?.GetValue<bool>() ?? false);
        return Results.Ok();
    });
    app.MapGet("/api/history", () => Results.Json(host.History?.Items.Take(100).Select(i => new { i.Text, i.Favorite, i.Count, lastUsed = i.LastUsed.ToString("MM-dd HH:mm") })));
    app.MapPost("/api/history/fav", async (HttpRequest r) =>
    {
        var b = await Body(r);
        host.History?.SetFavorite(b["text"]?.GetValue<string>() ?? "", b["favorite"]?.GetValue<bool>() ?? true);
        return Results.Ok();
    });
    app.MapGet("/api/report.md", async () =>
    {
        var md = await host.ReportMarkdownAsync();
        return md == null ? Results.NotFound(new { error = "감사 로그가 꺼져 있습니다" })
            : Results.File(Encoding.UTF8.GetBytes(md), "text/markdown; charset=utf-8", $"skydive-report-{DateTime.Now:yyyyMMdd-HHmm}.md");
    });
    app.MapPost("/api/report/open", async () =>
    {
        if (await host.ReportMarkdownAsync() == null || host.Recorder is not { } rec) return Results.NotFound(new { error = "스크린샷 기록이 꺼져 있습니다" });
        var file = Path.Combine(rec.SessionDir, "report.md");
        try { platform.OpenFile(file); } catch (Exception ex) { return Results.BadRequest(new { error = ex.Message }); }
        return Results.Json(new { file });
    });
    // ---------------------------------------------------------------- agent API (Claude Code via --mcp)
    JsonObject AgentStatus()
    {
        var cc = cfg.Integrations.ClaudeCode;
        var (app2, url2) = platform.TargetInfo();
        return new JsonObject
        {
            ["ready"] = host.AgentState is "idle" or "paused" or "acting",
            ["agent_state"] = host.AgentState, ["model"] = host.Model, ["console_busy"] = !host.IsIdle,
            ["current_job"] = jobs?.Current?.Id, ["target_app"] = app2, ["target_url"] = url2,
            ["read_only_mode"] = host.ReadOnly, ["login_required"] = host.LoginRequired, ["change_window_open"] = host.ChangeWindowOpen, ["change_window"] = host.ChangeWindowText,
            ["ticket"] = host.Ticket, ["ticket_required"] = cfg.Operations.ChangeTicket.Required, ["plan_required"] = cfg.Operations.RequirePlan,
            ["allow_changes"] = cc.AllowChanges, ["allow_plans"] = cc.AllowPlans, ["screenshots"] = cc.Screenshots,
            ["allowed_hosts"] = new JsonArray(cfg.BrowserAllowlist().Patterns.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
            ["consoles"] = new JsonArray(cfg.Endpoints.Select(e => (JsonNode)new JsonObject { ["name"] = e.Name, ["kind"] = e.Kind, ["url"] = e.Url }).ToArray()),
            ["kinds"] = "inspect = read-only (default); plan = read-only plan, a person approves it in the HUD; change = only if allow_changes",
        };
    }
    JsonObject JobResult(JobManager.Job j)
    {
        var o = jobs!.Describe(j);
        if (j.Screenshot && j.Finished && host.ShotPath(j.Shot) is { } f && File.Exists(f))
            o["screenshot_jpeg_base64"] = Convert.ToBase64String(File.ReadAllBytes(f));
        return o;
    }
    app.MapGet("/agent-api/status", () => { jobs!.Touch(); return Results.Json(AgentStatus()); });
    app.MapGet("/agent-api/observe", async () =>
    {
        jobs!.Touch();
        if (!host.IsIdle || host.AgentState == "acting")
            return Results.BadRequest(new { error = "콘솔이 작업 중이라 화면을 따로 읽지 않습니다. skydive_result로 작업을 기다리세요." });
        var o = await host.ObserveNowAsync();
        var els = new JsonArray(o.Ui.Take(250).Select(e => (JsonNode)new JsonObject
        {
            ["role"] = e.Role, ["label"] = host.Redact(e.Label), ["value"] = e.Value is { } v ? host.Redact(v) : null,
        }).ToArray());
        var (app2, url2) = platform.TargetInfo();
        return Results.Json(new JsonObject { ["app"] = app2 ?? o.App, ["url"] = url2, ["note"] = o.Note, ["elements"] = els, ["count"] = o.Ui.Count });
    });
    app.MapPost("/agent-api/jobs", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var (job, err) = jobs!.Create(b["task"]?.GetValue<string>() ?? "", b["kind"]?.GetValue<string>() ?? "inspect",
            b["expected_text"]?.GetValue<string>(), b["timeout_seconds"]?.GetValue<int>() ?? 0, b["screenshot"]?.GetValue<bool>() ?? false,
            b["client"]?.GetValue<string>());
        if (job == null) return Results.BadRequest(new { error = err });
        await jobs.WaitAsync(job.Id, Math.Clamp(b["wait_seconds"]?.GetValue<int>() ?? 25, 0, 55));
        return Results.Json(JobResult(job));
    });
    app.MapGet("/agent-api/jobs", () => Results.Json(new JsonArray(jobs!.Recent.Select(j => (JsonNode)jobs.Describe(j)).ToArray())));
    app.MapGet("/agent-api/jobs/{id}", async (string id, HttpRequest r) =>
    {
        var j = await jobs!.WaitAsync(id, int.TryParse(r.Query["wait"], out var w) ? Math.Clamp(w, 0, 55) : 0);
        return j == null ? Results.NotFound(new { error = "없는 작업입니다" }) : Results.Json(JobResult(j));
    });
    app.MapPost("/agent-api/jobs/{id}/cancel", (string id) =>
    {
        var err = jobs!.Cancel(id);
        return err == null ? Results.Json(jobs.Describe(jobs.Get(id)!)) : Results.BadRequest(new { error = err });
    });
    app.MapGet("/agent-api/report", async () =>
    {
        var md = await host.ReportMarkdownAsync();
        return md == null ? Results.NotFound(new { error = "감사 로그가 꺼져 있습니다" }) : Results.Text(host.Redact(md), "text/markdown; charset=utf-8");
    });

    app.MapPost("/api/login/resume", async () =>
    {
        var err = await host.ResumeAfterLoginAsync();
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/execmode", async (HttpRequest r) =>
    {
        var err = host.SetExecMode((await Body(r))["mode"]?.GetValue<string>() ?? "");
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/ticket", async (HttpRequest r) =>
    {
        var err = host.SetTicket((await Body(r))["ticket"]?.GetValue<string>());
        return err == null ? Results.Json(new { ticket = host.Ticket }) : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/plan", async (HttpRequest r) =>
    {
        var err = host.RequestPlan((await Body(r))["text"]?.GetValue<string>() ?? "");
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/plan/approve", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var err = host.ApprovePlan(b["id"]?.GetValue<string>() ?? "", b["reason"]?.GetValue<string>());
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/plan/reject", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var err = host.RejectPlan(b["id"]?.GetValue<string>() ?? "", b["note"]?.GetValue<string>());
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/evidence", async () =>
    {
        try
        {
            var res = await host.BuildEvidenceAsync();
            try { platform.OpenFile(Path.GetDirectoryName(res.Path)!); } catch (Exception) { }
            return Results.Json(new { file = res.Path, res.Files, res.AuditLines, res.Shots, res.ManifestSha256 });
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
    });
    app.MapPost("/api/warmup", () => { host.WarmUp(); return Results.Ok(); });
    app.MapPost("/api/stop", () => { host.Stop(); return Results.Ok(); });
    app.MapPost("/api/reset", () => { host.Reset(); return Results.Ok(); });
    app.MapPost("/api/confirm", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var id = b["id"]?.GetValue<string>() ?? "";
        var approved = b["approved"]?.GetValue<bool>() ?? false;
        var err = await host.AnswerAsync(id, approved, b["reason"]?.GetValue<string>(), b["approver"]?.GetValue<string>());
        return err == null ? Results.Ok() : Results.BadRequest(new { error = err });
    });
    app.MapPost("/api/restart", async () => Results.Json(new { ok = await host.StartAgentAsync() }));
    app.MapPost("/api/open", async (HttpRequest r) =>
    {
        var b = await Body(r);
        int i = b["index"]?.GetValue<int>() ?? -1;
        if (i < 0 || i >= cfg.Endpoints.Count) return Results.BadRequest(new { error = "알 수 없는 콘솔" });
        var ep = cfg.Endpoints[i];
        var url = UrlInfo.Parse(ep.Url);
        if (BrowserPolicy.Evaluate(url, cfg.BrowserAllowlist(), true).Verdict != UrlVerdict.Allowed)
            return Results.BadRequest(new { error = $"{ep.Url} 은(는) 허용 목록 밖입니다" });
        audit?.Write("open_console", ("name", ep.Name), ("url", ep.Url));
        if (platform.OpenUrl(ep.Url) is { } openError) return Results.BadRequest(new { error = openError });
        host.Publish("log", new JsonObject { ["level"] = "info", ["message"] = $"{ep.Name} 열기 → {ep.Url}" });
        return Results.Ok();
    });
    app.MapPost("/api/key", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var key = (b["key"]?.GetValue<string>() ?? "").Trim();
        try
        {
            if (key.Length == 0) platform.DeleteKey(cfg.Llm.CredentialTarget);
            else platform.WriteKey(cfg.Llm.CredentialTarget, key);
        }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        audit?.Write(key.Length == 0 ? "api_key_deleted" : "api_key_set", ("target", cfg.Llm.CredentialTarget));
        return Results.Json(new { ok = await host.StartAgentAsync() });
    });
    // ---------------------------------------------------------------- settings screen
    string ConfigTarget() => cfg.SourcePath ?? ConsoleConfig.CandidatePaths(baseDir).First();
    bool CanWriteDirectly(string path)
    {
        try
        {
            if (File.Exists(path)) { using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite); return true; }
            var dir = Path.GetDirectoryName(path)!;
            if (!Directory.Exists(dir)) return false;
            var probe = Path.Combine(dir, ".write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { return false; }
    }
    (JsonObject? Draft, string? Pem, string? Error) DraftFrom(JsonObject b)
    {
        if (b["config"] is not JsonObject d) return (null, null, "설정이 비어 있습니다");
        var pem = b["caPem"]?.GetValue<string>();
        return ((JsonObject)d.DeepClone(), string.IsNullOrWhiteSpace(pem) ? null : pem, null);
    }

    app.MapGet("/api/config", () =>
    {
        var target = ConfigTarget();
        JsonObject current;
        try { current = ConfigEditor.ToEditable(File.Exists(target) ? ConsoleConfig.Load(target) : cfg); }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException) { current = ConfigEditor.ToEditable(cfg); }
        var backups = Path.Combine(Path.GetDirectoryName(target) ?? ".", "backup");
        return Results.Json(new JsonObject
        {
            ["config"] = current,
            ["path"] = target,
            ["directWrite"] = CanWriteDirectly(target),
            ["managed"] = target.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), StringComparison.OrdinalIgnoreCase),
            ["caPath"] = ConfigEditor.CaPathFor(target),
            ["keyPresent"] = !string.IsNullOrEmpty(ReadKey()),
            ["sim"] = platform.IsSimulator,
            ["running"] = new JsonObject { ["errors"] = new JsonArray(host.Errors.Select(e => (JsonNode)e).ToArray()) },
            ["backups"] = new JsonArray((Directory.Exists(backups) ? Directory.GetFiles(backups, "console-*.json").OrderByDescending(f => f, StringComparer.Ordinal).Take(10) : Enumerable.Empty<string>())
                .Select(f => (JsonNode)Path.GetFileName(f)).ToArray()),
        });
    });
    app.MapPost("/api/config/validate", async (HttpRequest r) =>
    {
        var (draft, pem, err) = DraftFrom(await Body(r));
        if (draft == null) return Results.BadRequest(new { error = err });
        var (errors, warnings) = ConfigEditor.Validate(draft, baseDir, pem, ConfigTarget());
        JsonObject? before = null;
        try { before = File.Exists(ConfigTarget()) ? ConfigEditor.ToEditable(ConsoleConfig.Load(ConfigTarget())) : null; }
        catch (Exception) { }
        return Results.Json(new { errors, warnings, changes = ConfigEditor.Diff(before, draft) });
    });
    app.MapPost("/api/config/test", async (HttpRequest r) =>
    {
        var b = await Body(r);
        var (draft, pem, err) = DraftFrom(b);
        if (draft == null) return Results.BadRequest(new { error = err });
        ConsoleConfig probe;
        try { probe = ConfigEditor.Parse(draft); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { return Results.BadRequest(new { error = "설정 형식 오류: " + ex.Message }); }
        var what = b["what"]?.GetValue<string>() ?? "llm";
        // A key typed in the form but not saved yet, else the stored one; empty = no authentication.
        var typedKey = b["key"]?.GetValue<string>();
        var key = !string.IsNullOrEmpty(typedKey) ? typedKey
            : what == "stt" && probe.Stt.CredentialTarget.Length > 0 ? platform.ReadKey(probe.Stt.CredentialTarget) : ReadKey();
        if (b["noKey"]?.GetValue<bool>() == true) key = null;
        var result = what == "console"
            ? await EndpointProbe.TestConsoleUrlAsync(probe, b["url"]?.GetValue<string>() ?? "")
            : await EndpointProbe.TestModelEndpointAsync(probe, baseDir, what, key, pem);
        audit?.Write("config_test", ("what", what), ("ok", result.Ok.ToString()), ("summary", result.Summary));
        return Results.Json(result.ToJson());
    });
    app.MapPost("/api/config/save", async (HttpRequest r) =>
    {
        if (!host.IsIdle) return Results.Json(new { error = "작업·대기열·계획이 진행 중에는 설정을 바꿀 수 없습니다. 끝난 뒤 저장하세요" }, statusCode: 409);
        var b = await Body(r);
        var (draft, pem, err) = DraftFrom(b);
        if (draft == null) return Results.BadRequest(new { error = err });
        var target = ConfigTarget();
        if (pem != null && draft["llm"] is JsonObject llmNode) llmNode["caFile"] = ConfigEditor.CaPathFor(target);
        var (errors, _) = ConfigEditor.Validate(draft, baseDir, pem, target);
        if (errors.Count > 0) return Results.Json(new { error = "설정 오류가 있어 저장하지 않았습니다", errors }, statusCode: 400);
        var payload = ConfigEditor.Payload(draft, pem);
        List<string> changes;
        string how;
        if (CanWriteDirectly(target))
        {
            try { changes = ConfigEditor.Apply(payload, target, baseDir); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException) { return Results.BadRequest(new { error = ex.Message }); }
            how = "direct";
        }
        else
        {
            // Managed file: only an administrator may write it. The same executable, elevated through UAC, writes
            // exactly this payload (hash checked) and reports back through a result file.
            var pending = Path.Combine(logDir, "..", "pending");
            Directory.CreateDirectory(pending);
            var file = Path.Combine(Path.GetFullPath(pending), $"config-{Guid.NewGuid():N}.json");
            var resultFile = file + ".result.json";
            await File.WriteAllBytesAsync(file, payload);
            try
            {
                if (await platform.ApplyConfigElevatedAsync(file, ConfigEditor.Sha256(payload), target, resultFile) is { } problem)
                    return Results.BadRequest(new { error = problem });
                if (!File.Exists(resultFile)) return Results.BadRequest(new { error = "관리자 권한 저장 결과를 받지 못했습니다" });
                var res = JsonNode.Parse(await File.ReadAllTextAsync(resultFile))!;
                if (res["ok"]?.GetValue<bool>() != true) return Results.BadRequest(new { error = res["message"]?.GetValue<string>() ?? "저장 실패" });
                changes = res["changes"]!.AsArray().Select(c => c!.GetValue<string>()).ToList();
            }
            finally
            {
                try { File.Delete(file); File.Delete(resultFile); } catch (IOException) { }
            }
            how = "elevated";
        }
        audit?.Write("config_changed", ("file", target), ("how", how), ("count", changes.Count.ToString()), ("changes", string.Join(" | ", changes.Take(60))));
        Log($"config saved ({how}): {target}, {changes.Count} changes");
        bool restart = b["restart"]?.GetValue<bool>() != false && !platform.IsSimulator;
        if (restart) _ = Task.Run(async () => { await Task.Delay(1500); RestartConsole(); });
        return Results.Json(new { saved = true, how, changes, restarting = restart, path = target });
    });
    app.MapPost("/api/config/restart", () =>
    {
        if (!host.IsIdle) return Results.Json(new { error = "작업 중에는 다시 시작할 수 없습니다" }, statusCode: 409);
        if (platform.IsSimulator) return Results.BadRequest(new { error = "시뮬레이터에서는 다시 시작하지 않습니다" });
        _ = Task.Run(async () => { await Task.Delay(800); RestartConsole(); });
        return Results.Ok();
    });
    app.MapPost("/api/settings/open", () =>
        Results.Json(new { opened = !platform.IsSimulator && platform.OpenSettingsWindow($"{origin}/settings?t={token}") }));
    app.MapPost("/api/stt", async (HttpRequest r) =>
    {
        if (string.IsNullOrEmpty(cfg.Stt.BaseUrl)) return Results.BadRequest(new { error = "음성 인식 엔드포인트(stt.baseUrl)가 설정되지 않았습니다" });
        using var ms = new MemoryStream();
        await r.Body.CopyToAsync(ms);
        if (ms.Length < 1000) return Results.BadRequest(new { error = "녹음이 너무 짧습니다" });
        string? key = cfg.Stt.CredentialTarget.Length > 0 ? platform.ReadKey(cfg.Stt.CredentialTarget) : ReadKey();
        try
        {
            var text = await Stt.TranscribeAsync(cfg, baseDir, ms.ToArray(), r.ContentType ?? "audio/webm", key);
            return Results.Json(new { text });
        }
        catch (Exception ex)
        {
            return Results.BadRequest(new { error = "음성 인식 실패: " + ex.Message });
        }
    });
}

ConfigureApp(app);

try
{
    await app.StartAsync();
}
catch (IOException ex) when (port != 0)
{
    // The configured port is taken: fall back to any free loopback port.
    Log($"port {port} unavailable ({ex.Message}); using a free port");
    await app.DisposeAsync();
    port = 0;
    builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = baseDir, Args = Array.Empty<string>() });
    builder.Logging.ClearProviders();
    builder.WebHost.ConfigureKestrel(k => { k.Listen(IPAddress.Loopback, 0); k.AddServerHeader = false; k.Limits.MaxRequestBodySize = 25 * 1024 * 1024; });
    app = builder.Build();
    ConfigureApp(app);
    await app.StartAsync();
}
var addr = app.Urls.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
var bound = new Uri(addr);
origin = $"http://127.0.0.1:{bound.Port}";
var hudUrl = $"{origin}/?t={token}";
Log("HUD " + origin + " (token in the URL passed to the HUD window)");

if (!Flag("--no-hud") && !platform.IsSimulator)
{
    if (await platform.OpenHudAsync(hudUrl) is { } hudError)
    {
        // Without its window the console cannot be used or stopped: say why and leave instead of running unseen.
        Log(hudError);
        if (OperatingSystem.IsWindows())
            WindowsPlatform.Alert($"HUD 창을 열지 못해 콘솔을 종료합니다.\n\n{hudError}\n\nMicrosoft Edge가 설치되어 있는지, console.json의 ui.browserPath를 확인하세요.\n로그: {Path.Combine(logDir, "console.log")}");
        await app.StopAsync();
        await host.DisposeAsync();
        return 3;
    }
}
else
{
    Console.WriteLine("HUD: " + hudUrl);
}

await host.StartAgentAsync();
// A fresh install (example addresses) or a broken config: show the settings screen right away.
if (!platform.IsSimulator && !Flag("--no-hud") && (configErrors.Count > 0 || host.Errors.Count > 0))
    platform.OpenSettingsWindow($"{origin}/settings?t={token}");

// Tell local agents (SkydiveVcf.exe --mcp) where this console listens; the file is in this user's profile only.
string? linkFile = null;
if (jobs != null)
{
    try { linkFile = AgentLink.Write(AgentLink.DefaultPath(), $"{origin}/agent-api", agentToken); Log("agent link → " + linkFile); }
    catch (Exception ex) { host.Warnings.Add("Claude Code 연결 파일을 쓰지 못했습니다: " + ex.Message); }
}

// Ctrl+C, SIGTERM and Windows shutdown arrive through the host's lifetime.
app.Lifetime.ApplicationStopping.Register(() => exit.TrySetResult());
// The console lives as long as its HUD window when there is one.
_ = Task.Run(async () =>
{
    if (platform.IsSimulator || Flag("--no-hud")) return;
    await Task.Delay(30_000);
    while (true)
    {
        await Task.Delay(2000);
        if (!platform.HudAlive) { exit.TrySetResult(); return; }
    }
});
await exit.Task;
if (linkFile != null) AgentLink.Remove(linkFile, agentToken);
jobs?.Dispose();
await host.DisposeAsync();
await app.StopAsync();
platform.Dispose();
if (syslog != null) { await syslog.FlushAsync(TimeSpan.FromSeconds(2)); await syslog.DisposeAsync(); }
audit?.Dispose();
return 0;

/// <summary>Plain text log with rotation at 5 MB; never contains the API key or typed text.</summary>
sealed class FileLog
{
    private readonly string _path;
    private readonly object _lock = new();
    public FileLog(string path) => _path = path;

    public void Write(string line)
    {
        lock (_lock)
        {
            try
            {
                var fi = new FileInfo(_path);
                if (fi.Exists && fi.Length > 5 * 1024 * 1024) File.Move(_path, _path + ".1", true);
                File.AppendAllText(_path, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff} {line}\n");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>Speech to text through an OpenAI-compatible /audio/transcriptions endpoint (e.g. Whisper on PAIS).</summary>
static class Stt
{
    public static async Task<string> TranscribeAsync(ConsoleConfig cfg, string baseDir, byte[] audio, string contentType, string? key)
    {
        var handler = new HttpClientHandler { UseProxy = !cfg.Llm.NoProxy };
        if (!string.IsNullOrWhiteSpace(cfg.Llm.CaFile))
        {
            var bundle = new X509Certificate2Collection();
            bundle.ImportFromPemFile(ConsoleConfig.ResolvePath(cfg.Llm.CaFile, baseDir));
            handler.ServerCertificateCustomValidationCallback = (_, cert, _, errors) =>
            {
                if (errors == System.Net.Security.SslPolicyErrors.None) return true;
                if (cert == null || (errors & ~System.Net.Security.SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.AddRange(bundle);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(cert);
            };
        }
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(audio);
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType.Split(';')[0]);
        form.Add(file, "file", contentType.Contains("wav") ? "speech.wav" : "speech.webm");
        form.Add(new StringContent(cfg.Stt.Model), "model");
        if (!string.IsNullOrEmpty(cfg.Stt.Language)) form.Add(new StringContent(cfg.Stt.Language), "language");
        form.Add(new StringContent("json"), "response_format");
        using var req = new HttpRequestMessage(HttpMethod.Post, cfg.Stt.BaseUrl.TrimEnd('/') + "/audio/transcriptions") { Content = form };
        if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
        using var resp = await http.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();
        if (!resp.IsSuccessStatusCode) throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}");
        return (JsonNode.Parse(body)?["text"]?.GetValue<string>() ?? "").Trim();
    }
}
