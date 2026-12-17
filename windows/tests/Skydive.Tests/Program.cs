using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Skydive;
using Skydive.Policy;

// Minimal test runner: every static method below named T_* is a test. Exit code = number of failures.
var filter = args.FirstOrDefault();
var tests = typeof(Tests).GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)
    .Where(m => m.Name.StartsWith("T_") && (filter == null || m.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)))
    .OrderBy(m => m.Name).ToList();
int failed = 0, skipped = 0;
foreach (var m in tests)
{
    var sw = Stopwatch.StartNew();
    try
    {
        var r = m.Invoke(null, null);
        if (r is Task t) await t;
        Console.WriteLine($"  ok    {m.Name} ({sw.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        var inner = ex is System.Reflection.TargetInvocationException tie && tie.InnerException != null ? tie.InnerException : ex;
        if (inner is SkipException)
        {
            skipped++;
            Console.WriteLine($"  skip  {m.Name}: {inner.Message}");
            continue;
        }
        failed++;
        Console.WriteLine($"  FAIL  {m.Name}: {inner.GetType().Name}: {inner.Message}");
        if (Environment.GetEnvironmentVariable("TEST_VERBOSE") == "1") Console.WriteLine(inner.StackTrace);
    }
}
Console.WriteLine($"{tests.Count - failed - skipped} passed, {failed} failed, {skipped} skipped");
return failed;

sealed class SkipException(string m) : Exception(m);

static class A
{
    public static void True(bool c, string what = "") { if (!c) throw new Exception("expected true: " + what); }
    public static void False(bool c, string what = "") { if (c) throw new Exception("expected false: " + what); }
    public static void Eq<T>(T expected, T actual, string what = "")
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what} expected <{expected}> got <{actual}>");
    }
    public static void Contains(string hay, string needle) { if (!hay.Contains(needle)) throw new Exception($"<{hay}> does not contain <{needle}>"); }
    public static void Throws<T>(Action a) where T : Exception
    {
        try { a(); } catch (T) { return; }
        throw new Exception("expected " + typeof(T).Name);
    }
}

public static partial class Tests
{
    /// <summary>The live audit file, read the way the console reads it (shared with the open writer).</summary>
    /// <summary>Best-effort temp cleanup: Windows may hold a handle (AV scanner, late flush) for a moment.</summary>
    static void Cleanup(string dir)
    {
        for (var i = 0; i < 10; i++)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); return; }
            catch (IOException) { Thread.Sleep(200); }
            catch (UnauthorizedAccessException) { Thread.Sleep(200); }
        }
    }

    static string ReadAudit(AuditLog a) => string.Join("\n", AuditLog.ReadLinesShared(a.CurrentFile!));

    // ------------------------------------------------------------------ protocol

    public static void T_Agent_Pointer_Takeover_Rules()
    {
        // Agent pointer (default): the user may move their own mouse; clicks, wheel and keys still take over.
        A.False(PointerRules.IsTakeover(MouseActivity.Move, PointerMode.Agent, 500), "move with agent pointer");
        A.True(PointerRules.IsTakeover(MouseActivity.Button, PointerMode.Agent), "click with agent pointer");
        A.True(PointerRules.IsTakeover(MouseActivity.Wheel, PointerMode.Agent), "wheel with agent pointer");
        // System cursor: the cursor is shared, so a real move of more than 12 px takes over.
        A.False(PointerRules.IsTakeover(MouseActivity.Move, PointerMode.System, 12));
        A.True(PointerRules.IsTakeover(MouseActivity.Move, PointerMode.System, 13));
        A.False(PointerRules.IsTakeover(MouseActivity.Other, PointerMode.System));

        var cfg = ConsoleConfig.Parse("{}");
        A.Eq(PointerMode.Agent, cfg.Ui.PointerMode, "default");
        A.Eq(PointerMode.System, ConsoleConfig.Parse("{\"ui\":{\"systemCursor\":true}}").Ui.PointerMode);
        A.False(JsonSerializer.Serialize(cfg, ConsoleConfig.JsonOptions).Contains("pointerMode", StringComparison.OrdinalIgnoreCase), "computed property not saved");
        var shipped = ConsoleConfig.Load(Path.Combine(RepoRoot(), "config", "console.json"));
        A.False(shipped.Ui.SystemCursor, "shipped config uses the agent pointer");
    }

    public static void T_Agent_Cursor_Glide_And_Art()
    {
        var path = PointerRules.Glide((0, 0), (300, 120), PointerRules.GlideSteps((0, 0), (300, 120)));
        A.Eq((300, 120), path[^1], "ends on target");
        A.True(path.Count is >= 3 and <= 13, "steps " + path.Count);
        for (int i = 1; i < path.Count; i++) A.True(path[i].X >= path[i - 1].X && path[i].Y >= path[i - 1].Y, "monotonic");
        A.True(path[0].X > 300 / path.Count, "ease-out: first hop is the longest");
        A.Eq(3, PointerRules.GlideSteps((5, 5), (6, 6)), "short hop");
        A.Eq(13, PointerRules.GlideSteps((0, 0), (5000, 0)), "long hop capped");

        var art = AgentCursorArt.Render(false);
        int Alpha(byte[] a, int x, int y) => a[(y * AgentCursorArt.Size + x) * 4 + 3];
        A.Eq(AgentCursorArt.Size * AgentCursorArt.Size * 4, art.Length);
        A.True(Alpha(art, 0, 0) > 0, "tip at the top-left pixel");
        A.True(Alpha(art, 4, 12) == 255, "body is opaque");
        A.Eq(0, Alpha(art, 30, 2), "outside the arrow is transparent");
        // Premultiplied: no channel exceeds alpha.
        for (int i = 0; i < art.Length; i += 4) A.True(art[i] <= art[i + 3] && art[i + 1] <= art[i + 3] && art[i + 2] <= art[i + 3], "premultiplied at " + i / 4);
        // Body is violet (blue > red > green), pressed is brighter.
        int o = (12 * AgentCursorArt.Size + 4) * 4;
        A.True(art[o] > art[o + 2] && art[o + 2] > art[o + 1], "violet body");
        var pressed = AgentCursorArt.Render(true);
        A.True(pressed[o + 1] > art[o + 1], "pressed is brighter");
        // High DPI: 150 % gives a 48 px picture, same shape at the same relative spot.
        A.Eq(48, AgentCursorArt.SizeFor(1.5));
        var big = AgentCursorArt.Render(false, 1.5);
        A.Eq(48 * 48 * 4, big.Length);
        A.True(big[(18 * 48 + 6) * 4 + 3] == 255, "scaled body is opaque");
        A.Eq(0, big[(3 * 48 + 45) * 4 + 3], "scaled outside is transparent");
    }

    public static void T_Acl_Rights_Map_Generic_Bits()
    {
        // 0xE0010000 = GENERIC_READ|WRITE|EXECUTE|DELETE, as an inherited ACE shows it.
        A.Eq("수정", AclRights.Describe(-536805376));
        A.True(AclRights.CanChange(unchecked((int)0x40000000)), "generic write can change");
        A.False(AclRights.CanChange(unchecked((int)0xA0000000)), "generic read+execute cannot");
        A.Eq("모든 권한", AclRights.Describe(0x10000000));
        A.Eq("모든 권한", AclRights.Describe(AclRights.FullControl));
        A.Eq("쓰기", AclRights.Describe(AclRights.AppendData | AclRights.Synchronize));
        A.Eq("삭제·권한 변경", AclRights.Describe(AclRights.Delete | AclRights.WriteDac));
        A.False(AclRights.CanChange(AclRights.ReadAndExecute));
    }

    public static void T_Protocol_Parses_Core_Messages()
    {
        var a = (AgentEvent.Action)AgentEvent.Parse("""{"type":"action","id":"t1a1","step":1,"action":{"action":"click","target":"e3","irreversible":true}}""");
        A.Eq("t1a1", a.Id);
        A.Eq("click", a.Act.Kind);
        A.Eq("e3", a.Act.Target);
        A.True(a.Act.Irreversible);
        var ro = (AgentEvent.RequestObservation)AgentEvent.Parse("""{"type":"request_observation","seq":2,"settle":true,"max_wait_ms":3000}""");
        A.Eq(2UL, ro.Seq);
        A.True(ro.Settle);
        A.Eq((ulong?)3000, ro.MaxWaitMs);
        var m = (AgentEvent.MetricsEvent)AgentEvent.Parse("""{"type":"metrics","step":1,"ttft_ms":241,"first_action_ms":411,"total_ms":900,"actions":2}""");
        A.Eq((ulong?)411, m.M.FirstActionMs);
        A.True(AgentEvent.Parse("""{"type":"state","state":"paused"}""") is AgentEvent.State { Value: "paused" });
        A.True(AgentEvent.Parse("""{"type":"something_new"}""") is AgentEvent.Unknown { Type: "something_new" });
        var s = (AgentEvent.Action)AgentEvent.Parse("""{"type":"action","id":"x","step":3,"action":{"action":"scroll","target":"e1","dy":-5}}""");
        A.Eq(-5, s.Act.Dy);
        A.Eq("""{"action":"scroll","target":"e1","dy":-5}""", s.Act.ToJson());
    }

    public static void T_Protocol_Host_Messages_Match_Core_Shapes()
    {
        A.Eq("""{"type":"utterance","text":"뉴스","final":false}""", HostMessage.Utterance("뉴스", false));
        A.Eq("""{"type":"user_activity","kind":"mouse"}""", HostMessage.UserActivity("mouse"));
        A.Eq("""{"type":"action_result","id":"t1a1","ok":false,"error":"paused by user"}""", HostMessage.ActionResult("t1a1", false, "paused by user"));
        var obs = new Observation("Microsoft Edge", new List<Element>
        {
            new("e1", "button", "Add Segment", Frame: new double[] { 10, 20, 100, 30 }),
            new("e2", "textfield", "Name", "web-seg-01", Enabled: false),
        }) { Seq = 4, Regions = new List<double[]> { new double[] { 0, 0, 10.5, 10 } }, SettledMs = 250 };
        var json = JsonNode.Parse(HostMessage.Observation(obs))!.AsObject();
        A.Eq("observation", json["type"]!.GetValue<string>());
        A.Eq(4, json["seq"]!.GetValue<int>());
        A.Eq("Add Segment", json["ui"]![0]!["label"]!.GetValue<string>());
        A.Eq(false, json["ui"]![1]!["enabled"]!.GetValue<bool>());
        A.Eq(10.5, json["regions"]![0]![2]!.GetValue<double>());
        A.False(json.ContainsKey("crops"), "no crops key when none");
        A.Contains(HostMessage.Observation(obs), "\"frame\":[10,20,100,30]");
    }

    // ------------------------------------------------------------------ frame differ

    public static void T_FrameDiffer_Baseline_Change_And_Settle()
    {
        ulong now = 1000;
        var d = new FrameDiffer(cols: 4, rows: 2, threshold: 3, settleMs: 250, clock: () => now);
        var frame = new byte[40 * 20];
        A.Eq(0, d.Feed(40, 20, frame, 2).Count, "baseline reports nothing");
        A.False(d.Settled, "not settled right after the first frame");
        now += 300;
        A.True(d.Settled, "quiet for 300 ms");
        // light up the top-left tile (x 0..9, y 0..9)
        for (int y = 0; y < 10; y++) for (int x = 0; x < 10; x++) frame[y * 40 + x] = 200;
        var r = d.Feed(40, 20, frame, 2);
        A.Eq(1, r.Count);
        A.Eq("0,0,20,20", string.Join(",", r[0]), "scaled to screen pixels");
        A.False(d.Settled);
        var dirty = d.TakeDirty();
        A.Eq(1, dirty.Count);
        A.Eq(0, d.TakeDirty().Count, "taking clears");
        // a frame-size change counts as a change everywhere
        var big = d.Feed(80, 40, new byte[80 * 40], 1);
        A.Eq(1, big.Count);
        A.Eq("0,0,80,40", string.Join(",", big[0]));
    }

    public static void T_ElementBudget_Prefers_Page_Content()
    {
        var inWeb = Enumerable.Range(0, 100).Select(i => i >= 60).ToList(); // 60 chrome, 40 web
        var keep = ElementBudget.Select(inWeb, 50, chromeShare: 20);
        A.Eq(50, keep.Count);
        A.Eq(30, keep.Count(i => inWeb[i]), "page gets the budget minus the chrome share");
        A.Eq(20, keep.Count(i => !inWeb[i]), "chrome keeps its share");
        var shortPage = Enumerable.Range(0, 100).Select(i => i >= 95).ToList(); // 95 chrome, 5 web
        var k2 = ElementBudget.Select(shortPage, 50, chromeShare: 20);
        A.Eq(5, k2.Count(i => shortPage[i]), "all of a short page");
        A.Eq(45, k2.Count(i => !shortPage[i]), "unused page budget goes back to chrome");
        A.True(keep.SequenceEqual(keep.OrderBy(i => i)), "tree order");
        A.True(ElementBudget.IsOnScreen(new double[] { 5, 5, 10, 10 }, new double[] { 0, 0, 100, 100 }));
        A.False(ElementBudget.IsOnScreen(new double[] { 200, 5, 10, 10 }, new double[] { 0, 0, 100, 100 }));
    }

    // ------------------------------------------------------------------ network policy

    public static void T_HostAllowlist_Patterns()
    {
        var a = new HostAllowlist(new[] { ".vcf.local", "*.corp.bank", "nsx01.lab", "10.0.0.0/8", "192.168.10.5", "fd00::/8" });
        A.True(a.IsAllowed("vcf.local"), "dot pattern includes the domain");
        A.True(a.IsAllowed("VC-MGMT-A.vcf.local."), "case and trailing dot");
        A.False(a.IsAllowed("evilvcf.local"), "suffix needs a dot boundary");
        A.True(a.IsAllowed("x.corp.bank"));
        A.False(a.IsAllowed("corp.bank"), "*. means subdomains only");
        A.True(a.IsAllowed("nsx01.lab"));
        A.False(a.IsAllowed("nsx01.lab.evil.com"));
        A.True(a.IsAllowed("10.200.3.4"));
        A.False(a.IsAllowed("11.0.0.1"));
        A.True(a.IsAllowed("192.168.10.5"));
        A.False(a.IsAllowed("192.168.10.6"));
        A.True(a.IsAllowed("[fd12::1]"));
        A.True(a.IsAllowed("::ffff:10.1.2.3"), "IPv4-mapped IPv6");
        A.Eq(0, a.Invalid.Count);
        A.Eq(2, new HostAllowlist(new[] { "a*b.com", "10.0.0.0/40" }).Invalid.Count);
    }

    public static void T_UrlInfo_And_BrowserPolicy()
    {
        var allow = new HostAllowlist(new[] { ".vcf.local", "10.0.0.0/8" });
        var u = UrlInfo.Parse("vc-mgmt-a.vcf.local/ui/app/home")!;
        A.Eq("https", u.Scheme);
        A.Eq("vc-mgmt-a.vcf.local", u.Host);
        A.Eq(UrlVerdict.Allowed, BrowserPolicy.Evaluate(u, allow, true).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(UrlInfo.Parse("https://www.google.com/search?q=x"), allow, true).Verdict);
        A.Eq(UrlVerdict.InternalPage, BrowserPolicy.Evaluate(UrlInfo.Parse("edge://newtab/"), allow, true).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(UrlInfo.Parse("edge://settings/passwords"), allow, true).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(UrlInfo.Parse("chrome://flags"), allow, true).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(UrlInfo.Parse("file:///C:/Windows/System32"), allow, true).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(null, allow, true).Verdict, "unknown address fails closed");
        A.Eq(UrlVerdict.Allowed, BrowserPolicy.Evaluate(null, allow, false).Verdict);
        A.Eq(UrlVerdict.Blocked, BrowserPolicy.Evaluate(UrlInfo.Parse("ftp://10.1.1.1/"), allow, true).Verdict, "only http(s)");
        A.True(UrlInfo.Parse("search words here") == null, "search text is not a URL");
        A.Eq("10.1.2.3", UrlInfo.Parse("https://10.1.2.3:8443/login")!.Host);
    }

    public static void T_PrivateAddress()
    {
        foreach (var ip in new[] { "10.1.1.1", "172.31.255.1", "192.168.0.10", "127.0.0.1", "100.64.1.1", "fd00::1", "::1" })
            A.True(PrivateAddress.IsPrivate(IPAddress.Parse(ip)), ip);
        foreach (var ip in new[] { "8.8.8.8", "172.32.0.1", "1.1.1.1", "2001:4860::8888" })
            A.False(PrivateAddress.IsPrivate(IPAddress.Parse(ip)), ip);
    }

    // ------------------------------------------------------------------ keys

    public static void T_KeyChord_Normalises_Like_The_Core()
    {
        A.Eq("ctrl+shift+z", KeyChord.Parse("Shift + Ctrl + Z")!.Normalised);
        A.Eq("alt+cmd+esc", KeyChord.Parse("command+option+escape")!.Normalised);
        A.Eq("ctrl++", KeyChord.Parse("ctrl++")!.Normalised);
        A.Eq("enter", KeyChord.Parse("Return")!.Normalised);
        A.True(KeyChord.Parse("ctrl+a+b") == null, "two keys");
        A.Eq("17,67", string.Join(",", KeyChord.Parse("cmd+c")!.ToVirtualKeys()!), "cmd means ctrl on Windows");
        A.Eq("18,37", string.Join(",", KeyChord.Parse("alt+left")!.ToVirtualKeys()!));
        A.Eq("116", string.Join(",", KeyChord.Parse("F5")!.ToVirtualKeys()!));
        A.True(KeyChord.Parse("ctrl+banana")!.ToVirtualKeys() == null);
        A.True(KeyChord.IsExtended(0x25) && !KeyChord.IsExtended(0x41));
    }

    public static void T_Host_Blocks_Dangerous_Keys_Even_When_Approved()
    {
        foreach (var k in new[] { "win+r", "win", "ctrl+alt+delete", "ctrl+shift+esc", "alt+tab", "alt+f4", "ctrl+alt+t" })
            A.True(KeyChord.Parse(k)!.BlockedOnConsole() != null, k);
        foreach (var k in new[] { "ctrl+c", "enter", "alt+left", "f5", "ctrl+l", "tab" })
            A.True(KeyChord.Parse(k)!.BlockedOnConsole() == null, k);
        // on a page outside the allowlist only leaving it is possible
        foreach (var k in new[] { "ctrl+l", "Alt+Left", "escape", "F6" }) A.True(KeyChord.Parse(k)!.IsBrowserNavigation(), k);
        foreach (var k in new[] { "enter", "ctrl+a", "tab", "f5" }) A.False(KeyChord.Parse(k)!.IsBrowserNavigation(), k);
    }

    // ------------------------------------------------------------------ config and app policy

    static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d != null && !File.Exists(Path.Combine(d.FullName, "OpenSkydive.Vcf.sln"))) d = d.Parent;
        return d?.FullName ?? throw new Exception("repo root not found");
    }

    public static void T_Sample_Config_Is_Valid()
    {
        var root = RepoRoot();
        var cfg = ConsoleConfig.Load(Path.Combine(root, "config", "console.json"));
        var (errors, _) = cfg.Validate(root);
        A.Eq(0, errors.Count, string.Join(" | ", errors));
        A.True(cfg.Endpoints.Count >= 5 && cfg.Runbooks.Count >= 10);
        A.True(cfg.Apps.Launchers.ContainsKey("vcf browser"), "launcher names ignore case");
        var allow = cfg.BrowserAllowlist();
        foreach (var e in cfg.Endpoints) A.True(allow.IsAllowed(UrlInfo.Parse(e.Url)!.Host), e.Url);
        var env = cfg.AgentEnvironment("secret", root);
        A.Eq("windows", env["SKYDIVE_PLATFORM"]);
        A.Eq("secret", env["SKYDIVE_LLM_API_KEY"]);
        A.True(File.Exists(env["SKYDIVE_PROMPT_EXTRA_FILE"].Replace('\\', '/')), "profile path resolves");
        A.True(!env.ContainsKey("SKYDIVE_ALLOW_INSECURE_HTTP"));
    }

    public static async Task T_Config_Rejects_Unsafe_Settings()
    {
        var root = RepoRoot();
        ConsoleConfig Cfg(Action<ConsoleConfig> edit)
        {
            var c = ConsoleConfig.Load(Path.Combine(root, "config", "console.json"));
            edit(c);
            return c;
        }
        bool Has(ConsoleConfig c, string text) => c.Validate(root).Errors.Any(e => e.Contains(text));
        A.True(Has(Cfg(c => c.Llm.BaseUrl = "http://10.1.1.1:8000/v1"), "plain HTTP"));
        A.False(Has(Cfg(c => { c.Llm.BaseUrl = "http://10.1.1.1:8000/v1"; c.Llm.AllowInsecureHttp = true; }), "plain HTTP"));
        A.True(Has(Cfg(c => c.Llm.BaseUrl = "https://8.8.8.8/v1"), "public address"));
        A.True(Has(Cfg(c => c.Network.AllowedHosts = new() { "0.0.0.0/0" }), "every host"));
        A.True(Has(Cfg(c => c.Network.AllowedHosts = new()), "empty"));
        A.True(Has(Cfg(c => c.Apps.AllowedProcesses.Add("powershell")), "always blocked"));
        A.True(Has(Cfg(c => c.Apps.Launchers["x"] = new ConsoleConfig.Launcher { Path = @"C:\Windows\System32\cmd.exe" }), "blocked program"));
        A.True(Has(Cfg(c => c.Profile.PromptFile = "profiles/missing.md"), "file not found"));
        // DNS: a name that resolves outside the internal ranges is refused; an internal one passes.
        var c1 = Cfg(c => c.Llm.BaseUrl = "https://pais.vcf.local/v1");
        A.True(await c1.CheckLlmEndpointAsync(_ => Task.FromResult(new[] { IPAddress.Parse("203.0.113.9") })) != null);
        A.True(await c1.CheckLlmEndpointAsync(_ => Task.FromResult(new[] { IPAddress.Parse("10.20.0.5") })) == null);
        var c2 = Cfg(c => { c.Llm.BaseUrl = "https://llm-gw.bank.example/v1"; c.Network.LlmHosts = new() { "llm-gw.bank.example" }; });
        A.True(await c2.CheckLlmEndpointAsync(_ => throw new Exception("must not resolve")) == null, "explicit llmHosts");
    }

    public static void T_AppPolicy()
    {
        var p = new AppPolicy(new ConsoleConfig.AppsSection());
        A.True(p.Refusal("msedge.exe") == null);
        A.True(p.Refusal("MSEDGE") == null);
        A.True(p.Refusal("powershell") != null);
        A.True(p.Refusal("WindowsTerminal") != null);
        A.True(p.Refusal("notepad") != null, "not on the allowlist");
        A.True(p.IsBrowser("chrome"));
        var q = new AppPolicy(new ConsoleConfig.AppsSection { AllowedProcesses = new() { "msedge", "putty" } });
        A.True(q.Refusal("putty") != null, "blocked wins over allowed");
    }

    // ------------------------------------------------------------------ audit

    public static void T_Audit_Hash_Chain_Detects_Tampering()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skydive-audit-" + Guid.NewGuid().ToString("N")[..8]);
        var t = new DateTimeOffset(2026, 12, 16, 9, 0, 0, TimeSpan.FromHours(9));
        string file;
        using (var log = new AuditLog(dir, () => t))
        {
            A.True(log.Write("command", ("text", "NSX 세그먼트 목록 확인")));
            A.True(log.Write("action", ("action", "click e12"), ("ok", true)));
            file = log.CurrentFile!;
        }
        using (var log = new AuditLog(dir, () => t)) A.True(log.Write("goal_end", ("ok", true))); // chain continues across restarts
        var (ok, lines, problem) = AuditLog.Verify(file);
        A.True(ok, problem ?? "");
        A.Eq(3, lines);
        var all = File.ReadAllLines(file);
        File.WriteAllLines(file, new[] { all[0], all[2] }); // remove the middle line
        A.False(AuditLog.Verify(file).Ok, "removed line");
        File.WriteAllLines(file, new[] { all[0], all[1].Replace("click e12", "click e13"), all[2] });
        A.False(AuditLog.Verify(file).Ok, "edited line");
        Cleanup(dir);
    }

    // ------------------------------------------------------------------ screenshots

    sealed class SolidCapture : IScreenCapture
    {
        public CapturedFrame? Capture() => new(Enumerable.Repeat((byte)200, 400 * 300 * 4).ToArray(), 400, 300, 1600, 100, 50);
    }

    public static async Task T_Screenshots_In_Timeline_Order_With_Hashes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skydive-shots-" + Guid.NewGuid().ToString("N")[..8]);
        var audit = new AuditLog(Path.Combine(dir, "audit"));
        var rec = new ShotRecorder(Path.Combine(dir, "shots"), audit.SessionId, new SolidCapture(), audit, new ShotRecorder.Options(MaxWidth: 200, Quality: 70));
        var s1 = rec.Shot("command", "NSX 세그먼트 확인");
        audit.Write("command", ("text", "NSX 세그먼트 확인"), ("shot", s1));
        var s2 = rec.Shot("observe", "Microsoft Edge");
        audit.Write("observation", ("seq", 99L), ("app", "Microsoft Edge"), ("elements", 120), ("shot", s2)); // "seq" must not clash
        var s3 = rec.Shot("action", "click e7", new double[] { 150, 100, 80, 30 }); // screen coords; frame origin is (100,50)
        audit.Write("action", ("action", "click e7"), ("target", "button \"Add Segment\""), ("ok", true), ("shot", s3));
        audit.Write("goal_end", ("ok", true), ("summary", "완료"), ("shot", rec.Shot("result", "완료")));
        await rec.FlushAsync();
        await rec.DisposeAsync();
        var files = Directory.GetFiles(rec.SessionDir, "*.jpg").Select(Path.GetFileName).OrderBy(x => x).ToArray();
        A.Eq(4, files.Length);
        A.True(files[0]!.StartsWith("0001_") && files[0]!.EndsWith("_command.jpg") && files[2]!.EndsWith("_action.jpg"), string.Join(",", files));
        A.True(rec.PathOf(files[2]!) != null);
        A.True(rec.PathOf("../audit/x.jpg") == null && rec.PathOf("0001_x.jpg") == null, "only our own file names");
        var (ok, _, problem) = AuditLog.Verify(audit.CurrentFile!);
        A.True(ok, problem ?? "");
        var entries = TimelineReport.Read(audit.CurrentFile!, audit.SessionId);
        A.Eq("command,observation,action,goal_end", string.Join(",", entries.Select(e => e.Type)));
        A.True(entries.All(e => e.Shot != null && e.ShotSha != null), "every step has a picture and its hash");
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(rec.SessionDir, entries[2].Shot!)))).ToLowerInvariant();
        A.Eq(sha, entries[2].ShotSha, "recorded hash matches the file");
        var html = TimelineReport.Html(entries, audit.SessionId, n => n);
        A.Contains(html, "Add Segment");
        A.True(html.IndexOf(files[0]!) < html.IndexOf(files[3]!), "timeline order");
        // highlight: the red outline sits at the target, scaled with the frame (400 -> 200 px wide)
        var path = Environment.GetEnvironmentVariable("JPEG_TEST_OUT");
        if (!string.IsNullOrEmpty(path)) File.Copy(Path.Combine(rec.SessionDir, files[2]!), path + ".action.jpg", true);
        audit.Dispose(); // Windows cannot delete a file that is still open
        Cleanup(dir);
    }

    public static void T_Imaging_Highlight_And_Downscale()
    {
        var f = new CapturedFrame(new byte[100 * 80 * 4], 100, 80, 400, 0, 0);
        Imaging.StrokeRect(f, 20, 20, 30, 10, 2);
        int o = 18 * 400 + 30 * 4; // top edge, outside the rect by the thickness
        A.Eq((byte)0xFF, f.Bgra[o + 2], "red");
        A.Eq((byte)0, f.Bgra[(40 * 400) + 40 * 4 + 2], "inside untouched");
        var small = Imaging.FitWidth(f, 50);
        A.Eq(50, small.Width);
        A.Eq(40, small.Height);
        A.True(ReferenceEquals(f, Imaging.FitWidth(f, 200)), "small frames are kept");
    }

    // ------------------------------------------------------------------ operations rules

    public static void T_Change_Windows()
    {
        var w = new ChangeWindows(new[] { "Mon-Fri 22:00-06:00", "Sat 00:00-24:00" });
        A.Eq(0, w.Invalid.Count);
        A.True(w.IsOpen(new DateTime(2026, 12, 16, 23, 0, 0)), "Wed 23:00");
        A.True(w.IsOpen(new DateTime(2026, 12, 17, 5, 59, 0)), "Thu 05:59 (Wed night span)");
        A.False(w.IsOpen(new DateTime(2026, 12, 16, 14, 0, 0)), "Wed 14:00");
        A.True(w.IsOpen(new DateTime(2026, 12, 19, 13, 0, 0)), "Sat all day");
        A.False(w.IsOpen(new DateTime(2026, 12, 20, 3, 0, 0)), "Sun 03:00: Sat 00-24 does not cross midnight");
    }

    public static void T_Change_Windows_Edges()
    {
        var w = new ChangeWindows(new[] { "Fri 22:00-06:00" });
        A.True(w.IsOpen(new DateTime(2026, 12, 19, 2, 0, 0)), "Sat 02:00 belongs to Fri night");
        A.False(w.IsOpen(new DateTime(2026, 12, 20, 2, 0, 0)), "Sun 02:00");
        A.True(new ChangeWindows(Array.Empty<string>()).IsOpen(DateTime.Now), "no windows = always");
        A.Eq(2, new ChangeWindows(new[] { "Funday 1:00-2:00", "Mon 10:00-10:00" }).Invalid.Count);
    }

    public static void T_Redactor_And_Audit_Masking()
    {
        var r = new Redactor(Redactor.DefaultPatterns);
        A.Eq("고객 [마스킹됨] 조회", r.Apply("고객 900101-1234567 조회"));
        A.Contains(r.Apply("카드 1234-5678-9012-3456 확인"), "[마스킹됨]");
        A.Eq("password=*** 로 로그인", r.Apply("password=Secret123! 로 로그인"));
        A.Eq("vc-mgmt-a.vcf.local 10.20.30.40", r.Apply("vc-mgmt-a.vcf.local 10.20.30.40"), "hosts and IPs stay");
        var dir = Path.Combine(Path.GetTempPath(), "skydive-redact-" + Guid.NewGuid().ToString("N")[..8]);
        using (var a = new AuditLog(dir) { Redact = r.Apply })
        {
            a.Write("command", ("text", "주민번호 900101-1234567 사용자 찾기"));
            var line = ReadAudit(a);
            A.False(line.Contains("1234567"), "masked in the audit file");
            A.True(AuditLog.Verify(a.CurrentFile!).Ok);
        }
        Cleanup(dir);
    }

    public static void T_Ops_Helpers()
    {
        A.Eq("power off", OpsPolicy.MatchWord("click e9 button \"Power Off\"", new[] { "power off", "delete" }));
        A.True(OpsPolicy.MatchWord("Powered off hosts report", new[] { "power off" }) == null, "word boundary");
        A.Eq("재부팅", OpsPolicy.MatchWord("호스트 재부팅 실행", new[] { "재부팅" }));
        var t = "이름 '{{세그먼트 이름:web-seg-01}}', 게이트웨이 '{{Tier-1:T1-GW-01}}', 다시 {{세그먼트 이름}}";
        A.Eq("세그먼트 이름,Tier-1", string.Join(",", OpsPolicy.TemplateParams(t).Select(p => p.Name)));
        A.Eq("이름 'db-seg', 게이트웨이 'T1-GW-01', 다시 db-seg", OpsPolicy.FillTemplate(t, new Dictionary<string, string> { ["세그먼트 이름"] = "db-seg" }));
        A.True(OpsPolicy.IsSearchField(new Element("e1", "textfield", "Filter")));
        A.True(OpsPolicy.IsSearchField(new Element("e1", "textfield", "주소 및 검색 창")));
        A.False(OpsPolicy.IsSearchField(new Element("e1", "textfield", "Segment Name")));
        A.False(OpsPolicy.IsSearchField(new Element("e1", "button", "Search")), "only text fields");
    }

    public static void T_Command_History()
    {
        var path = Path.Combine(Path.GetTempPath(), "skydive-hist-" + Guid.NewGuid().ToString("N")[..8] + ".json");
        var h = new CommandHistory(path);
        var t0 = DateTimeOffset.Now;
        h.Add("경보 요약", t0);
        h.Add("NSX 세그먼트 확인", t0.AddMinutes(1));
        h.Add("경보 요약", t0.AddMinutes(2));
        A.Eq(2, h.Items.Count);
        A.Eq("경보 요약", h.Items[0].Text);
        A.Eq(2, h.Items[0].Count);
        h.SetFavorite("NSX 세그먼트 확인", true);
        A.Eq("NSX 세그먼트 확인", h.Items[0].Text, "favourites first");
        var again = new CommandHistory(path);
        A.Eq(2, again.Items.Count, "persisted");
        A.True(again.Items[0].Favorite);
        for (int i = 0; i < CommandHistory.Max + 20; i++) again.Add("명령 " + i, t0.AddHours(1 + i));
        A.Eq(CommandHistory.Max + 1, again.Items.Count, "cap keeps favourites");
        File.Delete(path);
    }

    public static async Task T_Syslog_Udp_Rfc5424()
    {
        using var listener = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        await using var fwd = new SyslogForwarder($"udp://127.0.0.1:{port}");
        fwd.Enqueue("""{"type":"action","ok":true}""");
        fwd.Enqueue("""{"type":"refused_observation","note":"Blocked"}""");
        var r1 = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var r2 = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var m1 = System.Text.Encoding.UTF8.GetString(r1.Buffer);
        var m2 = System.Text.Encoding.UTF8.GetString(r2.Buffer);
        A.True(m1.StartsWith("<134>1 ") && m1.Contains(" SkydiveVCF ") && m1.EndsWith("""{"type":"action","ok":true}"""), m1);
        A.True(m2.StartsWith("<132>1 "), "refusals are warnings: " + m2);
        A.True(SyslogForwarder.TryParse("tcp://siem.bank.local", out var sch, out _, out var p) && sch == "tcp" && p == 601);
        A.False(SyslogForwarder.TryParse("http://x", out _, out _, out _));
    }

    public static void T_Session_Report_Markdown()
    {
        var t = new DateTimeOffset(2026, 12, 16, 22, 0, 0, TimeSpan.FromHours(9));
        var entries = new List<TimelineReport.Entry>
        {
            new(t, 1, "command", "NSX 세그먼트 생성", "0001_c.jpg", "aa", null),
            new(t.AddSeconds(2), 2, "action", "click e3 button \"Add Segment\"", "0002_a.jpg", "bb", true),
            new(t.AddSeconds(4), 3, "confirm_request", "click e9 button \"Save\" — keyword save", "0003_x.jpg", "cc", null),
            new(t.AddSeconds(9), 4, "confirm_answer", "승인", null, null, true),
            new(t.AddSeconds(12), 5, "goal_end", "web-seg-01 생성 완료", "0004_r.jpg", "dd", true),
            new(t.AddSeconds(20), 6, "command", "Avi Pool 확인", null, null, null),
            new(t.AddSeconds(25), 7, "goal_end", "로그인이 필요합니다", null, null, false),
        };
        JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();
        entries[4] = entries[4] with { Text = "web-seg-01 생성 완료 검증: 상태 Success" };
        entries.Insert(4, new TimelineReport.Entry(t.AddSeconds(9), 4, "approval", "승인", null, null, true)
            { Raw = J("""{"id":"t1a3","reason":"CHG-77","approver2":"BANK\\kim","approver2Verified":true}""") });
        entries[2] = entries[2] with { Raw = J("""{"id":"t1a3"}""") };
        var md = SessionReport.Markdown(entries, "abc", "BANK\\chungsu", "PC01");
        A.Contains(md, "| 명령 | 2건 (완료 1 · 미완료 1) |");
        A.Contains(md, "| 1 | 22:00:00 | NSX 세그먼트 생성 | ✅ web-seg-01 생성 완료 | 상태 Success | 12.0s | 1 |");
        A.Contains(md, "| CHG-77 | BANK\\kim | ✅ 인증됨 | `0003_x.jpg` |");
        A.Contains(md, "📷 `0003_x.jpg`");
        A.Contains(md, "⚠️ 로그인이 필요합니다");
    }

    // ------------------------------------------------------------------ console host (real core + mock LLM)

    static async Task<(Skydive.Console.ConsoleHost Host, SimulatedDesktop Desk, AuditLog Audit, string Dir, System.Threading.Channels.ChannelReader<string> Events)> StartHost(Action<ConsoleConfig> edit)
    {
        if (CoreEnv() is not { } env) throw new SkipException("set SKYDIVE_AGENT_PATH and SKYDIVE_TEST_LLM_URL (scripts/test.sh does)");
        var root = RepoRoot();
        var cfg = ConsoleConfig.Load(Path.Combine(root, "config", "console.json"));
        cfg.Llm.BaseUrl = env.Url;
        edit(cfg);
        var dir = Path.Combine(Path.GetTempPath(), "skydive-host-" + Guid.NewGuid().ToString("N")[..8]);
        var audit = new AuditLog(dir);
        var desk = new SimulatedDesktop();
        var host = new Skydive.Console.ConsoleHost(cfg, root, desk, audit, () => "e2e-dummy-key", env.Agent, _ => { });
        var (events, _) = host.Subscribe();
        A.True(await host.StartAgentAsync(), string.Join(" | ", host.Errors));
        return (host, desk, audit, dir, events);
    }

    static async Task<JsonObject> Next(System.Threading.Channels.ChannelReader<string> r, string type, int ms = 15000)
    {
        using var cts = new CancellationTokenSource(ms);
        while (true)
        {
            var line = await r.ReadAsync(cts.Token);
            var o = JsonNode.Parse(line)!.AsObject();
            if (o["type"]!.GetValue<string>() == type) return o;
        }
    }

    public static async Task T_Host_ReadOnly_Auto_Denies_Changes()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => c.Operations.ReadOnlyDefault = true);
        await using var _ = host;
        A.True(host.ReadOnly);
        A.Eq(null, host.Say("메모에 '점검' 라고 쓰고 저장해줘"));
        await Next(ev, "finished");
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved, "save was not approved");
        A.Eq("", desk.Text, "typing into a non-search field was refused");
        var log = ReadAudit(audit);
        A.Contains(log, "\"type\":\"policy_denied\"");
        A.Contains(log, "\"readOnly\":true");
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Host_Approval_Needs_Reason_And_Second_Approver()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => { });
        await using var _ = host;
        host.Say("메모에 '정리' 라고 쓰고 저장해줘");
        var c1 = await Next(ev, "confirm");
        var id1 = c1["id"]!.GetValue<string>();
        A.Eq("승인 사유를 입력하세요", host.Answer(id1, true));
        A.Eq(null, host.Answer(id1, true, "CHG-1 점검 기록"));
        await Next(ev, "finished");
        A.Eq(SimulatedDesktop.Status.Saved, desk.NoteStatus);
        host.Say("방금 저장한 메모 삭제해줘");
        var c2 = await Next(ev, "confirm");
        var id2 = c2["id"]!.GetValue<string>();
        A.Eq("delete", c2["fourEyes"]?.GetValue<string>(), "delete is high risk");
        A.Contains(host.Answer(id2, true, "정리")!, "2차 승인자");
        A.Contains(host.Answer(id2, true, "정리", Environment.UserName)!, "본인과 달라야");
        A.Eq(null, host.Answer(id2, true, "정리", "kim.second"));
        await Next(ev, "finished");
        A.Eq(SimulatedDesktop.Status.Deleted, desk.NoteStatus);
        A.Contains(ReadAudit(audit), "\"approver2\":\"kim.second\"");
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    public static void T_Change_Control_Rules()
    {
        var t = new ConsoleConfig.ChangeTicketSection();
        A.Eq(("CHG0012345", (string?)null), ChangeControl.CheckTicket(" chg0012345 ", t));
        A.Eq("CR-2026", ChangeControl.CheckTicket("cr-2026", t).Ticket);
        A.True(ChangeControl.CheckTicket("", t).Error != null, "empty");
        A.True(ChangeControl.CheckTicket("CHG 1; DROP", t).Error != null, "format");
        var sn = new ConsoleConfig.ChangeTicketSection { Pattern = @"^CHG\d{7}$" };
        A.True(ChangeControl.CheckTicket("CHG1234567", sn).Error == null);
        A.True(ChangeControl.CheckTicket("CR-1234567", sn).Error != null, "custom pattern");
        A.Eq("번호가 붙은 단계가 없습니다 (계획을 다시 요청하세요)", ChangeControl.PlanProblem(true, "그냥 하면 됩니다"));
        A.Eq("계획 작성이 완료되지 않았습니다", ChangeControl.PlanProblem(false, "1. a"));
        A.Eq(null, ChangeControl.PlanProblem(true, "현재 상태: x\n1. a\n2) b"));
        var p = ChangeControl.MakePlan(7, "목표", " 현재 상태: x\n1. a\n2) b\n검증: c ", new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.FromHours(9)));
        A.Eq("P1217-007", p.Id);
        A.Eq(2, p.Steps);
        A.Eq(AuditLog.Sha256Hex("목표\n현재 상태: x\n1. a\n2) b\n검증: c"), p.Sha256, "hash over goal and trimmed text");
        A.Contains(ChangeControl.PlanRequest("세그먼트 추가"), "[계획 모드");
        var ex = ChangeControl.ExecuteApproved(p, "CHG0012345");
        A.Contains(ex, "P1217-007 (CHG0012345)");
        A.Contains(ex, "1. a");
        A.False(ConsoleConfig.Parse("{\"operations\":{\"changeTicket\":{\"pattern\":\"(\"}}}").Validate(RepoRoot()).Errors.Count == 0, "bad regex rejected");
    }

    public static async Task T_Host_Ticket_And_Plan_Required_Deny_Direct_Changes()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => { c.Operations.RequirePlan = true; c.Operations.ChangeTicket.Required = true; });
        await using var _ = host;
        host.Say("메모에 '정리' 라고 쓰고 저장해줘");
        await Next(ev, "finished");
        A.Contains(ReadAudit(audit), "변경요청 번호가 없습니다");
        A.Contains(host.SetTicket("CHG 1; x")!, "형식");
        A.Eq(null, host.SetTicket("chg0012345"));
        A.Eq("CHG0012345", host.Ticket);
        host.Say("메모에 '정리' 라고 쓰고 저장해줘");
        await Next(ev, "finished");
        A.Contains(ReadAudit(audit), "승인된 변경 계획 없이");
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved, "nothing saved without a plan");
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Host_Plan_Approve_Execute_And_Evidence()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => { c.Operations.RequirePlan = true; c.Operations.ChangeTicket.Required = true; });
        await using var _ = host;
        A.Eq(null, host.RequestPlan("NSX에 web-seg-02 세그먼트 만들어줘"));
        A.Eq("writing", (await Next(ev, "plan"))["state"]!.GetValue<string>());
        var plan = await Next(ev, "plan");
        A.Eq("ready", plan["state"]!.GetValue<string>(), plan.ToJsonString());
        A.Eq(3, plan["steps"]!.GetValue<int>());
        var id = plan["id"]!.GetValue<string>();
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved, "planning changed nothing");
        A.Contains(host.ApprovePlan(id, "CAB 승인")!, "변경요청 번호");
        host.SetTicket("CHG0012345");
        A.Eq("승인 사유를 입력하세요", host.ApprovePlan(id, ""));
        A.Contains(host.ApprovePlan("P0000-000", "x")!, "승인할 계획이 없습니다");
        A.Eq(null, host.ApprovePlan(id, "CAB 승인"));
        A.Eq("running", (await Next(ev, "plan"))["state"]!.GetValue<string>());
        var c = await Next(ev, "confirm");
        A.Eq(id, c["planId"]?.GetValue<string>(), "gate shows the approved plan");
        A.Eq("CHG0012345", c["ticket"]?.GetValue<string>());
        A.Eq(null, host.Answer(c["id"]!.GetValue<string>(), true, "계획 2단계", "kim.second"));
        var done = await Next(ev, "plan");
        A.Eq("done", done["state"]!.GetValue<string>());
        var log = ReadAudit(audit);
        A.Contains(log, "\"type\":\"plan_approved\"");
        A.Contains(log, "\"type\":\"plan_executed\"");
        A.Contains(log, $"\"planId\":\"{id}\"");
        A.Contains(log, "\"ticket\":\"CHG0012345\"");
        A.Contains(host.ApprovePlan(id, "again")!, "승인할 계획이 없습니다");

        var report = await host.ReportMarkdownAsync() ?? "";
        A.Contains(report, "| 변경요청 번호 | CHG0012345 |");
        A.Contains(report, "## 2.1 변경 계획");
        A.Contains(report, "**승인된 계획 " + id + "**");
        A.Contains(report, $"📋 계획 {id} 작성 (3단계");

        // Evidence package: builds, verifies, and any change is caught.
        var r = await host.BuildEvidenceAsync();
        A.True(r.AuditLines > 10 && File.Exists(r.Path), "built " + r.Path);
        var chk = Evidence.Verify(r.Path);
        A.True(chk.Ok, string.Join("; ", chk.Problems));
        A.True(chk.Facts.Any(f => f.Contains("CHG0012345")), "tickets in manifest");
        var bad = r.Path.Replace(".zip", "-tampered.zip");
        File.Copy(r.Path, bad);
        using (var z = System.IO.Compression.ZipFile.Open(bad, System.IO.Compression.ZipArchiveMode.Update))
        {
            var a = z.GetEntry("audit/session.jsonl")!;
            string text;
            using (var sr = new StreamReader(a.Open())) text = sr.ReadToEnd();
            var lines = text.Split('\n').Where(l => l.Length > 0).ToList();
            lines.RemoveAt(lines.Count / 2); // drop one record
            a.Delete();
            using (var sw = new StreamWriter(z.CreateEntry("audit/session.jsonl").Open())) sw.Write(string.Join("\n", lines) + "\n");
        }
        var chk2 = Evidence.Verify(bad);
        A.False(chk2.Ok);
        A.True(chk2.Problems.Any(p => p.Contains("기록이 빠졌습니다")), string.Join("; ", chk2.Problems));
        A.True(chk2.Problems.Any(p => p.Contains("audit/session.jsonl: 내용이 바뀌었습니다")), "file hash");
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    public static void T_Scripted_Llm_Reads_The_Core_Prompt()
    {
        var llm = new ScriptedLlm { MaxWaits = 2 }
            .Add(new("save", s => s.Contains("저장"), new[]
            {
                ScriptedLlm.Step.Click("button", "Add Segment"),
                ScriptedLlm.Step.ClickIfPresent("button", "Dismiss"),
                ScriptedLlm.Step.Type("web-seg-02"),
                ScriptedLlm.Step.Click("button", "Save", irreversible: true),
                ScriptedLlm.Step.WaitFor("row", "web-seg-02"),
                ScriptedLlm.Step.Done("검증: web-seg-02 Success"),
            }))
            .Planner(goal => "현재 상태: x\n1. a\n2. b");
        JsonNode Req(string user) => new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = "rules" }, new JsonObject { ["role"] = "user", ["content"] = user }) };
        string screen = "<screen app=\"Edge\">[{\"id\":\"e1\",\"role\":\"button\",\"label\":\"Add Segment\"},{\"id\":\"e2\",\"role\":\"button\",\"label\":\"Save\"}]</screen>";
        var said = "<said at=\"1s\">세그먼트 저장해줘</said>";
        A.Contains(llm.Respond(Req(screen + said)), "\"target\":\"e1\"");
        // Optional step skipped (no Dismiss on screen), so the next turn types.
        A.Contains(llm.Respond(Req(screen + said + "<results>\ne1 {} -> ok\n</results>")), "\"action\":\"type\"");
        var save = llm.Respond(Req(screen + said + "<results>\na -> ok\n</results><results>\nb -> ok\n</results>"));
        A.Contains(save, "\"target\":\"e2\"");
        A.Contains(save, "\"irreversible\":true");
        // The click failed: the same step is tried again.
        var all = screen + said + "<results>\na -> ok\n</results><results>\nb -> ok\n</results><results>\nc -> FAILED: covered\n</results>";
        A.Contains(llm.Respond(Req(all)), "\"target\":\"e2\"");
        // Saved; the new row arrives through <changes>, ids are found by label.
        all += "<results>\nd -> ok\n</results>";
        A.Contains(llm.Respond(Req(all)), "\"action\":\"wait\"");
        all += "<changes app=\"Edge\">\n+ {\"id\":\"e9\",\"role\":\"row\",\"label\":\"web-seg-02 | T1-GW-01 | Success\"}\n- e1\n</changes>";
        var done = llm.Respond(Req(all));
        A.Contains(done, "\"action\":\"done\"");
        A.Contains(done, "검증: web-seg-02 Success");
        A.True(llm.Trace.Any(t => t.Contains("retry 1")), string.Join(" | ", llm.Trace));
        // Plan mode and unknown commands.
        A.Contains(llm.Respond(Req(screen + "<said at=\"2s\">[계획 모드: 조회만] 세그먼트 추가</said>")), "1. a");
        A.Contains(llm.Respond(Req(screen + "<said at=\"3s\">아무거나</said>")), "시나리오가 없습니다");
        // A step whose element never shows ends the goal as failed.
        var w = new ScriptedLlm { MaxWaits = 1 }.Add(new("x", _ => true, new[] { ScriptedLlm.Step.Click("button", "Nope") }));
        w.Respond(Req(screen + said));
        A.Contains(w.Respond(Req(screen + said)), "실패: 단계 1");
        var ui = ScriptedLlm.LiveUi(all);
        A.Eq(2, ui.Count, "e1 removed, e9 added");
        A.Eq(3, ScriptedLlm.SseFrames("{\"action\":\"done\"}\n").Count() - 1, "role, content, stop (+[DONE])");
    }

    public static async Task T_Scripted_Llm_Drives_The_Real_Core()
    {
        if (CoreEnv() is not { } env) throw new SkipException("needs the core binary");
        var llm = new ScriptedLlm()
            .Add(new("note", s => s.Contains("메모"), new[]
            {
                ScriptedLlm.Step.Click("textfield", "Note body"),
                ScriptedLlm.Step.Type("시나리오 메모"),
                ScriptedLlm.Step.Click("button", "Save", irreversible: true),
                ScriptedLlm.Step.Done("저장했습니다. 검증: 상태 saved"),
            }));
        await using var srv = await Skydive.Console.ScriptedLlmServer.StartAsync(llm);
        var root = RepoRoot();
        var cfg = ConsoleConfig.Load(Path.Combine(root, "config", "console.json"));
        cfg.Llm.BaseUrl = srv.BaseUrl;
        var dir = Path.Combine(Path.GetTempPath(), "skydive-scripted-" + Guid.NewGuid().ToString("N")[..8]);
        var audit = new AuditLog(dir);
        var desk = new SimulatedDesktop();
        var host = new Skydive.Console.ConsoleHost(cfg, root, desk, audit, () => "dummy", env.Agent, _ => { });
        var (ev, _) = host.Subscribe();
        A.True(await host.StartAgentAsync(), string.Join(" | ", host.Errors));
        A.Eq(null, host.Say("메모에 시나리오 메모 쓰고 저장"));
        var c = await Next(ev, "confirm");
        A.Eq(null, host.Answer(c["id"]!.GetValue<string>(), true, "시험"));
        var f = await Next(ev, "finished");
        A.True(f["ok"]!.GetValue<bool>(), f.ToJsonString() + " | " + string.Join(" | ", llm.Trace));
        A.Contains(f["summary"]!.GetValue<string>(), "검증:");
        A.Eq(SimulatedDesktop.Status.Saved, desk.NoteStatus);
        A.Eq("시나리오 메모", desk.Text);
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    sealed class FakeConsoleApi : Skydive.Console.McpBridge.IConsoleApi
    {
        public List<(string Method, string Path, string? Body)> Calls { get; } = new();
        public Func<string, (int, string)> Reply { get; set; } = _ => (200, "{\"ok\":true}");
        public Task<(int Status, string Body)> SendAsync(HttpMethod method, string path, JsonObject? body, CancellationToken ct)
        {
            Calls.Add((method.Method, path, body?.ToJsonString()));
            return Task.FromResult(Reply(path));
        }
    }

    public static async Task T_Mcp_Bridge_Speaks_Json_Rpc()
    {
        var api = new FakeConsoleApi();
        JsonObject Req(int id, string method, JsonNode? p = null) => new() { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = p };
        var init = await Skydive.Console.McpBridge.HandleAsync(Req(1, "initialize", new JsonObject { ["protocolVersion"] = "2025-03-26", ["capabilities"] = new JsonObject() }), api);
        A.Eq("2025-03-26", init!["result"]!["protocolVersion"]!.GetValue<string>(), "echo a supported version");
        A.Eq("skydive-vcf", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());
        A.Eq(null, await Skydive.Console.McpBridge.HandleAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }, api), "no reply to notifications");
        var list = await Skydive.Console.McpBridge.HandleAsync(Req(2, "tools/list"), api);
        var names = list!["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        A.Eq("skydive_status,skydive_observe,skydive_run,skydive_result,skydive_cancel,skydive_jobs,skydive_report", string.Join(",", names));
        A.False(names.Any(n => n.Contains("approve")), "no tool approves anything");
        A.Eq(-32601, (await Skydive.Console.McpBridge.HandleAsync(Req(3, "resources/list"), api))!["error"]!["code"]!.GetValue<int>());

        api.Reply = path => path == "/jobs" ? (200, "{\"job_id\":\"j1\",\"state\":\"completed\",\"verified\":true,\"screenshot_jpeg_base64\":\"AAAA\"}") : (200, "{}");
        var run = await Skydive.Console.McpBridge.HandleAsync(Req(4, "tools/call", new JsonObject { ["name"] = "skydive_run", ["arguments"] = new JsonObject { ["task"] = "NSX 세그먼트 목록 확인", ["expected_text"] = "web-seg-01", ["wait_seconds"] = 99 } }), api);
        var content = run!["result"]!["content"]!.AsArray();
        A.Contains(content[0]!["text"]!.GetValue<string>(), "\"verified\": true");
        A.Eq("image", content[1]!["type"]!.GetValue<string>(), "screenshot as an image block");
        var sent = JsonNode.Parse(api.Calls.Last().Body!)!;
        A.Eq("inspect", sent["kind"]!.GetValue<string>(), "inspect by default");
        A.Eq(55, sent["wait_seconds"]!.GetValue<int>(), "wait capped");
        A.True((await Skydive.Console.McpBridge.HandleAsync(Req(5, "tools/call", new JsonObject { ["name"] = "skydive_run", ["arguments"] = new JsonObject() }), api))!["result"]!["isError"]!.GetValue<bool>(), "task required");
        api.Reply = _ => (503, "{\"error\":\"콘솔이 실행 중이 아닙니다\"}");
        var down = await Skydive.Console.McpBridge.HandleAsync(Req(6, "tools/call", new JsonObject { ["name"] = "skydive_status" }), api);
        A.True(down!["result"]!["isError"]!.GetValue<bool>());
        A.Contains(down["result"]!["content"]![0]!["text"]!.GetValue<string>(), "실행 중이 아닙니다");
        A.Eq("/jobs/j%201?wait=30", (await Task.Run(async () => { await Skydive.Console.McpBridge.HandleAsync(Req(7, "tools/call", new JsonObject { ["name"] = "skydive_result", ["arguments"] = new JsonObject { ["job_id"] = "j 1" } }), api); return api.Calls.Last().Path; })));

        // Over real stdio streams: one request per line, one response per line.
        api.Reply = _ => (200, "{\"ready\":true}");
        var input = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Req(1, "initialize").ToJsonString() + "\n" + new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" }.ToJsonString() + "\n" + Req(2, "tools/call", new JsonObject { ["name"] = "skydive_status" }).ToJsonString() + "\n"));
        var output = new MemoryStream();
        A.Eq(0, await Skydive.Console.McpBridge.RunAsync(input, output, api));
        var lines = System.Text.Encoding.UTF8.GetString(output.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        A.Eq(2, lines.Length, "initialize + tools/call answered, notification not");
        A.True(lines.All(l => JsonNode.Parse(l)!["jsonrpc"]!.GetValue<string>() == "2.0"));
        A.Contains(Skydive.Console.McpBridge.SkillText(), "name: skydive-vcf");

        // The link file names a live process only.
        var link = Path.Combine(Path.GetTempPath(), "skydive-link-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        Skydive.Console.AgentLink.Write(link, "http://127.0.0.1:1/agent-api", "tok");
        A.Eq(("http://127.0.0.1:1/agent-api", "tok"), Skydive.Console.AgentLink.Read(link)!.Value);
        Skydive.Console.AgentLink.Remove(link, "other");
        A.True(File.Exists(link), "another console's file is left alone");
        Skydive.Console.AgentLink.Remove(link, "tok");
        A.False(File.Exists(link));
    }

    public static async Task T_Jobs_From_Claude_Code_Follow_The_Console_Rules()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c =>
        {
            c.Integrations.ClaudeCode.Enabled = true;
            c.Operations.ChangeTicket.Required = true;
            c.Operations.RequirePlan = true;
        });
        await using var _ = host;
        var cfg = host.Config;
        using var jobs = new Skydive.Console.JobManager(host, cfg, audit);
        A.Contains(jobs.Create("메모 저장해줘", "change", null, 0, false).Error!, "allowChanges");
        A.Contains(jobs.Create("vCenter 로그인 password=Secret123", "inspect", null, 0, false).Error!, "비밀");
        // Read-only inspection: navigation clicks are fine, the screen is checked for the expected text.
        var (j1, e1) = jobs.Create("README 열고 뒤로 가서 mac 폴더 열어줘", "inspect", "Package.swift", 60, true);
        A.Eq(null, e1);
        var r1 = await jobs.WaitAsync(j1!.Id, 30);
        A.Eq("completed", r1!.State, jobs.Describe(r1).ToJsonString());
        A.Eq(true, r1.Verified, r1.Evidence ?? "");
        A.False(j1.Screenshot, "screenshots stay off unless the console allows them");
        A.Contains(ReadAudit(audit), "\"source\":\"claude-code\"");
        // An inspection that tries to change something is refused by the console, not by trust.
        var (j2, _) = jobs.Create("메모에 '정리' 라고 쓰고 저장해줘", "inspect", null, 60, false);
        var r2 = await jobs.WaitAsync(j2!.Id, 30);
        A.True(r2!.Finished, r2.State);
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved, "inspect job saved nothing");
        // A plan waits for a person; the agent has no way to approve it.
        var (j3, _) = jobs.Create("NSX에 web-seg-02 세그먼트 만들어줘", "plan", null, 120, false);
        var w = await jobs.WaitAsync(j3!.Id, 2);
        for (int i = 0; i < 40 && w!.State != "plan_ready"; i++) { await Task.Delay(250); w = jobs.Get(j3.Id); }
        A.Eq("plan_ready", w!.State, jobs.Describe(w).ToJsonString());
        A.Contains(jobs.Describe(w)["next"]!.GetValue<string>(), "HUD");
        A.True(w.PlanText!.Contains("1."), "plan text returned to Claude Code");
        host.SetTicket("CHG0012345");
        A.Eq(null, host.ApprovePlan(w.PlanId!, "운영자 승인"));     // the person, in the HUD
        var c = await Next(ev, "confirm");
        A.Eq(null, host.Answer(c["id"]!.GetValue<string>(), true, "운영자", "kim.second"));
        var done = await jobs.WaitAsync(j3.Id, 30);
        A.Eq("completed", done!.State, jobs.Describe(done).ToJsonString());
        var log = ReadAudit(audit);
        A.Contains(log, $"\"jobId\":\"{j3.Id}\"");
        A.Contains(log, "\"state\":\"plan_ready\"".Replace("plan_ready", "completed"));
        // Cancel a queued job.
        var (j4, _) = jobs.Create("README 열어줘", "inspect", null, 60, false);
        A.Eq(null, jobs.Cancel(j4!.Id));
        A.Eq("cancelled", jobs.Get(j4.Id)!.State);
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    public static void T_Quick_Commands_And_Close_Ups()
    {
        A.Eq("alt+left", QuickCommands.Parse("뒤로")!.Action.Keys);
        A.Eq("alt+left", QuickCommands.Parse("뒤로 가기 해줘")!.Action.Keys);
        A.Eq("f5", QuickCommands.Parse("새로고침해요.")!.Action.Keys);
        A.Eq(5, QuickCommands.Parse("아래로 스크롤해줘")!.Action.Dy);
        A.Eq(-5, QuickCommands.Parse("Scroll up")!.Action.Dy);
        A.Eq("ctrl+tab", QuickCommands.Parse("다음 탭")!.Action.Keys);
        var down = QuickCommands.Parse("내려")!;
        A.Eq(down, QuickCommands.Parse("조금 더", down), "again repeats the last one");
        A.Eq(null, QuickCommands.Parse("더"), "nothing to repeat");
        A.Eq(null, QuickCommands.Parse("README 열어줘"));
        A.Eq(null, QuickCommands.Parse("NSX에서 아래로 스크롤해서 Down 세그먼트 찾아줘"), "a task, not a quick command");

        var f = new CapturedFrame(Enumerable.Range(0, 10 * 8 * 4).Select(i => (byte)i).ToArray(), 10, 8, 40, 100, 200);
        var c = Imaging.Crop(f, 2, 3, 4, 2);
        A.Eq((4, 2, 102.0, 203.0), (c.Width, c.Height, c.OriginX, c.OriginY));
        A.Eq(f.Bgra[3 * 40 + 2 * 4], c.Bgra[0], "first pixel");
        var edge = Imaging.Crop(f, -50, -50, 500, 500);
        A.Eq((10, 8), (edge.Width, edge.Height), "clipped to the frame");
        A.Eq("90,180,40,60", string.Join(",", Imaging.Around(new[] { 100.0, 200.0, 20.0, 20.0 }, 10, 20)));

        var ring = AgentCursorArt.Ring(60, 40, 4, 8);
        A.Eq(60 * 40 * 4, ring.Length);
        A.True(ring[(20 * 60 + 1) * 4 + 3] > 200, "left edge drawn");
        A.Eq(0, ring[(20 * 60 + 30) * 4 + 3], "inside transparent");

        var stt = ConsoleConfig.Parse("{\"stt\":{\"baseUrl\":\"https://8.8.8.8/v1\"}}").Validate(RepoRoot()).Errors;
        A.True(stt.Any(e => e.Contains("stt.baseUrl") && e.Contains("public")), string.Join("; ", stt));
        A.False(ConsoleConfig.Parse("{\"stt\":{\"baseUrl\":\"https://10.0.0.5/v1\"}}").Validate(RepoRoot()).Errors.Any(e => e.Contains("stt")));
    }

    public static async Task T_Host_Quick_Commands_And_Rehearsal()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => c.Operations.RequireApprovalReason = false);
        await using var _ = host;
        A.Eq(null, host.Say("아래로 스크롤해줘"));
        var q = await Next(ev, "quick");
        A.Eq("아래로 스크롤", q["name"]!.GetValue<string>());
        A.True(host.IsIdle, "no agent goal for a quick command");
        A.Contains(ReadAudit(audit), "\"quick\":\"아래로 스크롤\"");

        A.Contains(host.SetExecMode("yolo")!, "run, rehearse, guide");
        A.Eq(null, host.SetExecMode("rehearse"));
        host.Say("메모에 '정리' 라고 쓰고 저장해줘");
        await Next(ev, "finished", 30000);
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved, "rehearsal sends no input");
        var log = ReadAudit(audit);
        A.Contains(log, "\"type\":\"rehearsed_action\"");
        A.Contains(log, "\"type\":\"would_confirm\"");
        A.Contains(log, "\"execMode\":\"rehearse\"");
        A.Eq(null, host.SetExecMode("run"));
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Host_Session_Expiry_Pauses_And_Resumes()
    {
        if (CoreEnv() is not { } env) throw new SkipException("needs the core binary");
        // A scripted model, so the run after sign-in is deterministic: steps already done are skipped by what is on screen.
        var llm = new ScriptedLlm().Add(new("browse", s => s.Contains("Sources"), new[]
        {
            ScriptedLlm.Step.ClickIfPresent("link", "mac"),
            ScriptedLlm.Step.Click("link", "Sources"),
            ScriptedLlm.Step.Done("열었습니다"),
        }));
        await using var srv = await Skydive.Console.ScriptedLlmServer.StartAsync(llm);
        var cfg = ConsoleConfig.Load(Path.Combine(RepoRoot(), "config", "console.json"));
        cfg.Llm.BaseUrl = srv.BaseUrl;
        cfg.Integrations.ClaudeCode.Enabled = true;
        var dir = Path.Combine(Path.GetTempPath(), "skydive-login-" + Guid.NewGuid().ToString("N")[..8]);
        var audit = new AuditLog(dir);
        var desk = new SimulatedDesktop();
        desk.PerformAsync(AgentAction.OpenApp("Browser")).Wait();
        var host = new Skydive.Console.ConsoleHost(cfg, RepoRoot(), desk, audit, () => "dummy", env.Agent, _ => { });
        var (ev, _) = host.Subscribe();
        A.True(await host.StartAgentAsync(), string.Join(" | ", host.Errors));
        using var jobs = new Skydive.Console.JobManager(host, cfg, audit);
        desk.ExpireAfterActions = 2;           // the console session expires in the middle of the goal
        var (job, jerr) = jobs.Create("mac 폴더 열고 Sources 열어줘", "inspect", "/mac/Sources", 120, false);
        A.Eq(null, jerr);
        var login = await Next(ev, "login", 20000);
        A.Eq("required", login["state"]!.GetValue<string>());
        A.True(host.LoginRequired);
        for (int i = 0; i < 40 && jobs.Get(job!.Id)!.State != "awaiting_login"; i++) await Task.Delay(100);
        A.Eq("awaiting_login", jobs.Get(job!.Id)!.State, "the Claude Code job waits for the sign-in");
        A.Contains(jobs.Describe(jobs.Get(job.Id)!)["next"]!.GetValue<string>(), "로그인");
        string? early = null;
        for (int i = 0; i < 20; i++) { early = await host.ResumeAfterLoginAsync(); if (early?.Contains("멈추는 중") != true) break; await Task.Delay(200); }
        A.Contains(early!, "아직 로그인 화면");
        desk.LoginScreen = false;              // the operator signs in
        A.Eq(null, await host.ResumeAfterLoginAsync());
        A.False(host.LoginRequired);
        var done = await jobs.WaitAsync(job.Id, 30);
        A.Eq("completed", done!.State, jobs.Describe(done).ToJsonString() + " | " + string.Join(" / ", llm.Trace));
        A.Eq(true, done.Verified, done.Evidence ?? "");
        A.Eq("/mac/Sources", desk.CurrentPath);
        var log = ReadAudit(audit);
        A.Contains(log, "\"type\":\"login_required\"");
        A.Contains(log, "\"type\":\"login_resumed\"");
        A.Contains(log, "[로그인 후 이어서]");
        A.Contains(await host.ResumeAfterLoginAsync() ?? "", "멈춘 작업이 없습니다");
        await host.DisposeAsync();
        audit.Dispose();
        Cleanup(dir);
    }

    public static void T_Scripted_Llm_Scrolls_Until_Found()
    {
        var llm = new ScriptedLlm { MaxWaits = 3 }.Add(new("find", _ => true, new[]
        {
            ScriptedLlm.Step.ScrollUntil("link", "web-vm-0120", "table", "Virtual Machines", 10),
            ScriptedLlm.Step.Done("found"),
        }));
        JsonNode Req(string user) => new JsonObject { ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = user }) };
        var screen = "<screen app=\"Edge\">[{\"id\":\"e1\",\"role\":\"table\",\"label\":\"Virtual Machines\"},{\"id\":\"e2\",\"role\":\"link\",\"label\":\"web-vm-0005\"}]</screen><said at=\"1s\">찾아줘</said>";
        var r1 = llm.Respond(Req(screen));
        A.Contains(r1, "\"action\":\"scroll\"");
        A.Contains(r1, "\"target\":\"e1\"");
        A.Contains(r1, "\"dy\":10");
        var r2 = llm.Respond(Req(screen + "<changes app=\"Edge\">\n+ {\"id\":\"e9\",\"role\":\"link\",\"label\":\"web-vm-0120\"}\n</changes>"));
        A.Contains(r2, "\"summary\":\"found\"");
        var never = new ScriptedLlm { MaxWaits = 2 }.Add(new("x", _ => true, new[] { ScriptedLlm.Step.ScrollUntil("link", "nope", "table", "Virtual Machines", 5) }));
        for (int i = 0; i < 2; i++) never.Respond(Req(screen));
        A.Contains(never.Respond(Req(screen)), "실패: 단계 1");
    }

    public static async Task T_Host_Change_Window_Closed_Denies()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => c.Operations.ChangeWindows = new() { "Sun 02:00-03:00" });
        await using var _ = host;
        host.Now = () => new DateTime(2026, 12, 16, 14, 0, 0); // Wednesday afternoon
        host.Say("메모에 '야간' 라고 쓰고 저장해줘");
        await Next(ev, "finished");
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Saved);
        A.Contains(ReadAudit(audit), "변경 허용 시간");
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Host_Queue_Runs_In_Order()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => c.Operations.RequireApprovalReason = false);
        await using var _ = host;
        A.Eq(null, host.Enqueue("README 열고 뒤로 가서 mac 폴더 열어줘"));
        A.Eq(null, host.Enqueue("뒤로 가서 docs 폴더 열어줘"));
        A.Eq(1, host.Queue.Count, "second waits");
        await Next(ev, "finished");
        await Next(ev, "finished");
        A.Eq("/docs", desk.CurrentPath);
        A.Eq(0, host.Queue.Count);
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Host_Watchdog_Stops_Runaway_Goal()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => { c.Operations.MaxActionsPerGoal = 1; c.Operations.RequireApprovalReason = false; });
        await using var _ = host;
        host.Say("README 열고 뒤로 가서 mac 폴더 열어줘");
        await Next(ev, "finished");
        A.True(desk.CurrentPath != "/mac", "stopped before the goal completed");
        A.Contains(ReadAudit(audit), "\"type\":\"watchdog\"");
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    public static async Task T_Audit_Chain_Across_Days_And_Screenshot_Hashes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skydive-days-" + Guid.NewGuid().ToString("N")[..8]);
        var day1 = new DateTimeOffset(2026, 12, 15, 23, 59, 0, TimeSpan.FromHours(9));
        var day2 = day1.AddMinutes(2);
        var now = day1;
        var audit = new AuditLog(dir, () => now);
        var rec = new ShotRecorder(Path.Combine(dir, "shots"), audit.SessionId, new SolidCapture(), audit, new ShotRecorder.Options(200, 60), () => now);
        audit.Write("command", ("text", "야간 점검"), ("shot", rec.Shot("command")));
        await rec.FlushAsync();
        now = day2;
        audit.Write("goal_end", ("ok", true), ("summary", "완료"));
        await rec.DisposeAsync();
        audit.Dispose();
        var res = AuditLog.VerifyDirectory(dir);
        A.Eq(2, res.Count);
        A.True(res.All(r => r.Ok), string.Join(" | ", res.Select(r => r.Problem)));
        A.Eq(1, res[0].Shots, "screenshot re-hashed");
        A.Eq(res[0].LastHash, res[1].FirstPrev, "day 2 continues day 1");
        // a replaced picture is detected
        var shot = Directory.GetFiles(rec.SessionDir, "*.jpg")[0];
        var bytes = File.ReadAllBytes(shot);
        bytes[^3] ^= 0x55;
        File.WriteAllBytes(shot, bytes);
        A.Contains(AuditLog.VerifyDirectory(dir)[0].Problem ?? "", "was changed");
        // removing day 1 entirely breaks the link into day 2 only if day 1 existed in between: rename to simulate a gap
        File.WriteAllBytes(shot, bytes.Select((b, i) => i == bytes.Length - 3 ? (byte)(b ^ 0x55) : b).ToArray());
        var files = Directory.GetFiles(dir, "audit-*.jsonl").OrderBy(f => f).ToArray();
        File.Copy(files[0], Path.Combine(dir, "audit-2026-12-14.jsonl"));
        var gap = AuditLog.VerifyDirectory(dir);
        A.True(gap.Any(r => !r.Ok && (r.Problem ?? "").Contains("previous day")), "an inserted or replaced day file breaks the cross-day link");
        Cleanup(dir);
    }

    public static async Task T_Host_Restarts_A_Crashed_Agent()
    {
        var (host, desk, audit, dir, ev) = await StartHost(c => c.Operations.RequireApprovalReason = false);
        await using var _ = host;
        await Next(ev, "status"); // starting
        var pid = host.AgentPid ?? throw new Exception("no agent");
        Process.GetProcessById(pid).Kill();
        await Next(ev, "status"); // exited, restarting
        var sw = Stopwatch.StartNew();
        while ((host.AgentPid is null || host.AgentPid == pid || host.AgentState is "exited" or "starting") && sw.ElapsedMilliseconds < 10000) await Task.Delay(100);
        A.True(host.AgentPid is { } p2 && p2 != pid, "a new agent process runs");
        A.Eq(null, host.Say("README 열고 뒤로 가서 mac 폴더 열어줘"));
        var fin = await Next(ev, "finished");
        A.Eq("/mac", desk.CurrentPath, "the restarted agent works: " + fin.ToJsonString());
        A.Contains(ReadAudit(audit), "\"type\":\"agent_restart\"");
        await host.DisposeAsync(); // stop the agent and flush before closing the log
        audit.Dispose();
        Cleanup(dir);
    }

    // ------------------------------------------------------------------ jpeg

    public static void T_Jpeg_Encoder_Writes_A_Complete_Baseline_Stream()
    {
        int w = 37, h = 21;
        var px = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int o = (y * w + x) * 4;
                px[o] = (byte)(x * 6); px[o + 1] = (byte)(y * 12); px[o + 2] = 200; px[o + 3] = 255;
            }
        var jpg = JpegEncoder.EncodeBgra(px, w, h, w * 4, 75);
        A.True(jpg[0] == 0xFF && jpg[1] == 0xD8, "SOI");
        A.True(jpg[^2] == 0xFF && jpg[^1] == 0xD9, "EOI");
        int sof = Array.FindIndex(jpg, 0, jpg.Length - 1, b => b == 0xFF) ;
        A.True(sof >= 0);
        var path = Environment.GetEnvironmentVariable("JPEG_TEST_OUT");
        if (!string.IsNullOrEmpty(path)) File.WriteAllBytes(path, jpg); // decoded by scripts/test.sh with Pillow
    }

    // ------------------------------------------------------------------ simulator + session (no core)

    sealed class FakeTransport : IAgentTransport
    {
        public readonly System.Threading.Channels.Channel<AgentEvent> Ch = System.Threading.Channels.Channel.CreateUnbounded<AgentEvent>();
        public readonly List<string> Sent = new();
        public System.Threading.Channels.ChannelReader<AgentEvent> Events => Ch.Reader;
        public void Send(string line) { lock (Sent) Sent.Add(line); }
        public string[] Snapshot() { lock (Sent) return Sent.ToArray(); }
    }

    static async Task Until(Func<bool> cond, int ms = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (!cond() && sw.ElapsedMilliseconds < ms) await Task.Delay(10);
        if (!cond()) throw new Exception("timed out waiting");
    }

    public static async Task T_Session_Takeover_Drops_Late_Actions_And_Withdraws_Confirm()
    {
        var tr = new FakeTransport();
        var desk = new SimulatedDesktop();
        var events = new List<LiveEvent>();
        var confirmOpened = new TaskCompletionSource();
        var s = new LiveSession(tr, desk, async (id, a, reason, ct) =>
        {
            confirmOpened.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }, e => { lock (events) events.Add(e); });
        s.Start();
        s.Say("메모 써줘", true);
        tr.Ch.Writer.TryWrite(new AgentEvent.State("acting"));
        tr.Ch.Writer.TryWrite(new AgentEvent.ConfirmRequest("t1a1", AgentAction.Click("e4"), "delete"));
        await confirmOpened.Task.WaitAsync(TimeSpan.FromSeconds(3));
        tr.Ch.Writer.TryWrite(new AgentEvent.Action("t1a2", 1, AgentAction.Click("e2"))); // held behind the dialog
        s.UserActivity("mouse");
        await Until(() => { lock (events) return events.Any(e => e is LiveEvent.ConfirmWithdrawn); });
        await Until(() => tr.Snapshot().Any(l => l.Contains("\"t1a2\"")));
        A.True(tr.Snapshot().Any(l => l.Contains("\"id\":\"t1a2\",\"ok\":false,\"error\":\"paused by user\"")), "late action dropped");
        A.False(tr.Snapshot().Any(l => l.Contains("\"type\":\"confirm\"")), "a withdrawn confirm is never answered");
        A.Eq(null, desk.Focused, "the desktop was not touched");
        // the core reports the pause; actions after that are new again
        tr.Ch.Writer.TryWrite(new AgentEvent.State("paused"));
        await Until(() => s.State == "paused");
        A.False(s.UserHasControl);
        s.Say("다시 해줘", true);
        tr.Ch.Writer.TryWrite(new AgentEvent.Action("t2a1", 1, AgentAction.Click("e2")));
        await Until(() => tr.Snapshot().Any(l => l.Contains("\"id\":\"t2a1\",\"ok\":true")));
        A.Eq("e2", desk.Focused);
        await s.StopAsync();
    }

    public static async Task T_Session_Answers_Repeated_Ids_Without_Rerunning()
    {
        var tr = new FakeTransport();
        var desk = new SimulatedDesktop();
        var s = new LiveSession(tr, desk, (_, _, _, _) => Task.FromResult(true));
        s.Start();
        tr.Ch.Writer.TryWrite(new AgentEvent.Action("t1a1", 1, AgentAction.Click("e2")));
        tr.Ch.Writer.TryWrite(new AgentEvent.Action("t1a2", 1, AgentAction.Type("x")));
        tr.Ch.Writer.TryWrite(new AgentEvent.Action("t1a2", 1, AgentAction.Type("x")));
        await Until(() => tr.Snapshot().Count(l => l.Contains("action_result")) == 3);
        A.Eq("x", desk.Text, "typed once");
        await s.StopAsync();
    }

    // ------------------------------------------------------------------ real core + mock LLM

    static (string Agent, string Url)? CoreEnv()
    {
        var agent = Environment.GetEnvironmentVariable("SKYDIVE_AGENT_PATH");
        var url = Environment.GetEnvironmentVariable("SKYDIVE_TEST_LLM_URL");
        return string.IsNullOrEmpty(agent) || string.IsNullOrEmpty(url) || !File.Exists(agent) ? null : (agent, url);
    }

    public static async Task T_Live_Session_Against_Real_Core_With_Windows_Profile()
    {
        if (CoreEnv() is not { } env) throw new SkipException("set SKYDIVE_AGENT_PATH and SKYDIVE_TEST_LLM_URL (scripts/test.sh does)");
        var root = RepoRoot();
        var cfg = ConsoleConfig.Load(Path.Combine(root, "config", "console.json"));
        cfg.Llm.BaseUrl = env.Url;
        var agentEnv = cfg.AgentEnvironment("e2e-dummy-key", root);
        using var bridge = new AgentBridge(env.Agent, agentEnv);
        bridge.Start();
        var desk = new SimulatedDesktop();
        var finished = new List<LiveEvent.Finished>();
        var confirms = new List<string>();
        int executed = 0;
        bool approve = true;
        var s = new LiveSession(bridge, desk, (id, a, reason, ct) =>
        {
            lock (confirms) confirms.Add($"{a.Describe()} | {reason}");
            return Task.FromResult(approve);
        }, e =>
        {
            if (e is LiveEvent.Finished f) lock (finished) finished.Add(f);
            if (e is LiveEvent.ActionExecuted) Interlocked.Increment(ref executed);
        });
        s.Start();
        int Done() { lock (finished) return finished.Count; }

        // 1) spoken compound command (partial, then final), then a follow-up on the same timeline
        s.Say("README", false);
        s.Say("README 열고 뒤로 가서 mac 폴더 열어줘", true);
        await Until(() => Done() >= 1, 15000);
        s.Say("뒤로 가서 docs 폴더 열어줘", true);
        await Until(() => Done() >= 2, 15000);
        A.Eq("/docs", desk.CurrentPath);

        // 2) the VCF profile's risky words gate "Save": the operator approves
        s.Say("메모에 'VCF 점검 완료' 라고 쓰고 저장해줘", true);
        await Until(() => Done() >= 3, 15000);
        lock (confirms) A.True(confirms.Any(c => c.Contains("save")), "save went through the gate: " + string.Join(" / ", confirms));
        A.Eq(SimulatedDesktop.Status.Saved, desk.NoteStatus);

        // 3) the operator denies a delete: nothing is deleted
        approve = false;
        s.Say("방금 저장한 메모 지워줘", true);
        await Until(() => Done() >= 4, 15000);
        A.True(desk.NoteStatus != SimulatedDesktop.Status.Deleted, "denied delete did not run");

        // 4) takeover right after the first action of a new goal
        approve = true;
        int before = executed;
        s.Say("메모에 '중단' 라고 쓰고 저장해줘", true);
        await Until(() => executed > before, 15000);
        s.UserActivity("mouse");
        await Until(() => Done() >= 5, 15000);
        lock (finished) A.True(finished[^1].Summary.StartsWith("paused"), finished[^1].Summary);
        await s.StopAsync();
        bridge.Shutdown();
    }
}
