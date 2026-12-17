using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Skydive.Policy;
using Skydive.Windows;
using Skydive.Windows.Interop;

namespace Skydive.Console;

/// <summary>
/// <c>SkydiveVcf.exe --selftest</c>: proves on the real machine (an operator PC inside the bank, or a CI runner)
/// that the Windows side works, without an LLM. A local test page shaped like an NSX segments screen (navigation,
/// filter, data grid, "Add Segment" form, checkbox, password field, a covered button, a link to a host outside the
/// allowlist) opens in the dedicated Edge profile; the console then observes and acts on it through UI Automation
/// and SendInput exactly as the agent would, and the page reports what really happened. Every check gets a
/// screenshot; the result is report.html + report.json (exit code = number of failed checks).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SelfTest
{
    public sealed record Check(string Name, bool Ok, string Detail, string? Shot, long Ms, bool Info = false);

    private readonly ConsoleConfig _baseCfg;
    private readonly string _outDir;
    private readonly Action<string> _log;
    private readonly ConcurrentQueue<string> _events = new();
    private readonly List<Check> _checks = new();
    private readonly string _pageToken = Guid.NewGuid().ToString("N")[..12];
    private volatile bool _vcExpired;
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _vcSnapshots = new();
    private int _port;

    /// <summary>One line per step as it happens (CI prints it even when the run is cut short).</summary>
    private void Progress(string line)
    {
        try { File.AppendAllText(Path.Combine(_outDir, "progress.log"), $"{DateTime.Now:HH:mm:ss} {line}\n"); } catch (IOException) { }
    }

    public SelfTest(ConsoleConfig cfg, string outDir, Action<string> log)
    {
        _baseCfg = cfg;
        _outDir = outDir;
        _log = log;
        Directory.CreateDirectory(outDir);
    }

    public async Task<int> RunAsync(string baseDir)
    {
        var started = DateTimeOffset.Now;
        var app = StartPageServer();
        await app.StartAsync();
        _port = new Uri(app.Urls.First()).Port;
        var pageUrl = $"http://127.0.0.1:{_port}/selftest/page?k={_pageToken}";

        // A config for the test: the page's host is the only allowed host; a throw-away browser profile.
        var cfg = ConsoleConfig.Parse(JsonSerializer.Serialize(_baseCfg, ConsoleConfig.JsonOptions));
        cfg.Network.AllowedHosts = new() { "127.0.0.1" };
        cfg.Network.BlockUnknownBrowserHosts = true;
        var profile = Path.Combine(_outDir, "browser-profile");
        var browser = HudWindow.FindBrowser(cfg.Ui.BrowserPath) ?? "msedge.exe";
        cfg.Apps.Launchers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["VCF Browser"] = new ConsoleConfig.Launcher
            {
                Path = browser,
                Args = new() { "--user-data-dir=" + profile, "--force-renderer-accessibility", "--no-first-run", "--no-default-browser-check",
                               "--disable-sync", "--disable-extensions", "--new-window", "--window-size=1280,900", "--window-position=20,20" },
            },
        };
        using var audit = new AuditLog(Path.Combine(_outDir, "audit"));
        using var platform = new WindowsPlatform(cfg);
        var desk = (UiaDesktop)platform.Desktop;
        var capture = platform.CreateCapture(cfg)!;
        await using var shots = new ShotRecorder(Path.Combine(_outDir, "shots"), audit.SessionId, capture, audit, new ShotRecorder.Options(1400, 70));
        audit.Write("selftest_start", ("version", typeof(SelfTest).Assembly.GetName().Version?.ToString()), ("browser", browser));

        Observation obs = new();
        async Task<Observation> Look(int settleMs = 1500)
        {
            await desk.WaitForSettleAsync((ulong)settleMs);
            obs = await desk.ObserveAsync();
            return obs;
        }
        Element? Find(string role, string label) => obs.Ui.FirstOrDefault(e => e.Role == role && e.Label.Contains(label, StringComparison.OrdinalIgnoreCase));
        bool Saw(string ev, int ms = 3000)
        {
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < ms)
            {
                if (_events.Contains(ev)) return true;
                Thread.Sleep(50);
            }
            return false;
        }
        async Task Step(string name, Func<Task<(bool Ok, string Detail)>> body, bool info = false, double[]? highlight = null)
        {
            var sw = Stopwatch.StartNew();
            (bool ok, string detail) r;
            Progress($"START {name}");
            // No step may hang the run: a stuck step fails after its limit and the next one starts.
            var limit = TimeSpan.FromSeconds(name.StartsWith("시나리오", StringComparison.Ordinal) ? 200 : 90);
            try
            {
                var work = Task.Run(body);
                r = await Task.WhenAny(work, Task.Delay(limit)) == work ? await work : (false, $"{(int)limit.TotalSeconds}초 안에 끝나지 않았습니다");
            }
            catch (Exception ex) { r = (false, ex.GetType().Name + ": " + ex.Message); }
            var shot = shots.Shot("check", name, highlight);
            _checks.Add(new Check(name, r.ok, r.detail, shot, sw.ElapsedMilliseconds, info));
            _log($"[selftest] {(r.ok ? "PASS" : info ? "INFO" : "FAIL")} {name}: {r.detail}");
            Progress($"{(r.ok ? "PASS" : info ? "INFO" : "FAIL")} {name} ({sw.ElapsedMilliseconds} ms): {r.detail}");
            audit.Write("selftest_check", ("name", name), ("ok", r.ok), ("detail", r.detail), ("shot", shot));
        }

        await Step("전용 브라우저 실행", async () =>
        {
            UiaDesktop.Launch(cfg.Apps.Launchers["VCF Browser"], pageUrl);
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 30_000)
            {
                await Task.Delay(700);
                await Look(500);
                if (Find("button", "Add Segment") != null) return (true, $"{obs.App} · {sw.ElapsedMilliseconds} ms");
            }
            return (false, $"30초 안에 시험 페이지를 읽지 못했습니다 (대상: {obs.App}, 메모: {obs.Note})");
        });

        await Step("UI Automation 관측", async () =>
        {
            var sw = Stopwatch.StartNew();
            await Look();
            var took = sw.ElapsedMilliseconds;
            // The form (checkbox, password) only appears after "Add Segment"; it is checked in the steps that use it.
            var need = new (string Role, string Label)[] { ("button", "Add Segment"), ("textfield", "Filter"), ("link", "Segments"), ("button", "Toggle Banner"), ("row", "web-seg-01") };
            var missing = need.Where(n => Find(n.Role, n.Label) == null).Select(n => $"{n.Role} \"{n.Label}\"").ToList();
            return (missing.Count == 0 && obs.Ui.Count >= 15, $"요소 {obs.Ui.Count}개, {took} ms" + (missing.Count > 0 ? " · 못 찾음: " + string.Join(", ", missing) : ""));
        });

        await Step("UIA 응답 시간", async () =>
        {
            var times = new List<long>();
            for (int i = 0; i < 3; i++) { var sw = Stopwatch.StartNew(); await desk.ObserveAsync(); times.Add(sw.ElapsedMilliseconds); }
            var avg = times.Average();
            return (avg < 2500, $"관측 평균 {avg:0} ms (3회: {string.Join(", ", times)})");
        }, info: true);

        await Step("주소 읽기·허용 판정", async () =>
        {
            await Task.CompletedTask;
            var (_, url) = platform.TargetInfo();
            return (url != null && url.Contains("127.0.0.1") && obs.Note?.Contains("Blocked") != true, $"주소 {url ?? "(읽지 못함)"}");
        });

        await Step("데이터그리드 행 라벨", async () =>
        {
            await Look(300);
            var row = obs.Ui.FirstOrDefault(e => e.Role == "row" && e.Label.Contains("web-seg-01"));
            return (row != null && row.Label.Contains('|') || row?.Label.Contains("T1-GW-01") == true, row == null ? "행을 찾지 못함" : $"\"{row.Label}\"");
        });

        await Step("실제 마우스 클릭 (Add Segment)", async () =>
        {
            var b = Find("button", "Add Segment") ?? throw new Exception("button not found");
            var r = await desk.PerformAsync(AgentAction.Click(b.Id));
            return (r.Ok && Saw("click:add-segment"), r.Ok ? "페이지가 클릭을 받음" : r.Error!);
        });

        await Step("에이전트 포인터 (사용자 커서 유지)", async () =>
        {
            if (cfg.Ui.SystemCursor) return (true, "ui.systemCursor = true: 시스템 커서 모드 (확인 생략)");
            await Look(500);
            var b = Find("button", "Toggle Banner") ?? throw new Exception("button not found");
            // Where "the user" left the mouse: a corner away from the button.
            int hx = Native.GetSystemMetrics(0) - 6, hy = Native.GetSystemMetrics(1) - 6;
            Native.SetCursorPos(hx, hy);
            await Task.Delay(100);
            int shownBefore = platform.Cursor?.Shown ?? 0;
            var r = await desk.PerformAsync(AgentAction.Click(b.Id));
            var clicked = r.Ok && Saw("click:banner");
            await Task.Delay(150);
            Native.GetCursorPos(out var now);
            bool home = Math.Abs(now.X - hx) <= 1 && Math.Abs(now.Y - hy) <= 1;
            var cur = platform.Cursor;
            bool overlay = cur is { Available: true } && cur.Shown > shownBefore;
            // Put the page back as it was (banner hidden) for the checks that follow.
            if (clicked) { await Look(300); if (Find("button", "Toggle Banner") is { } b2) await desk.PerformAsync(AgentAction.Click(b2.Id)); await Task.Delay(300); }
            return (clicked && home && overlay,
                $"{(clicked ? "페이지가 클릭을 받음" : "클릭 실패: " + r.Error)} · 커서 {(home ? "제자리" : $"이동됨 ({now.X},{now.Y})")}"
                + $" · 에이전트 커서 {(overlay ? "표시" : "없음")}{(cur?.ExcludedFromCapture == true ? " (캡처 제외)" : cur is { Available: true } ? " (캡처에서 가림 처리)" : "")}");
        });

        await Step("텍스트 입력 (Segment Name)", async () =>
        {
            await Look(800);
            var f = Find("textfield", "Segment Name") ?? throw new Exception("form field not found (form did not open?)");
            var c = await desk.PerformAsync(AgentAction.Click(f.Id));
            var t = await desk.PerformAsync(AgentAction.Type("skydive-selftest 한글"));
            return (c.Ok && t.Ok && Saw("input:name=skydive-selftest 한글"), t.Ok ? "페이지 값 일치(한글 포함)" : t.Error!);
        });

        await Step("체크박스 상태 변경", async () =>
        {
            await Look(300);
            var cb = Find("checkbox", "Advertise") ?? throw new Exception("checkbox not found");
            var r = await desk.PerformAsync(AgentAction.Click(cb.Id));
            await Look(500);
            var after = Find("checkbox", "Advertise");
            return (r.Ok && Saw("check:advertise=true") && after?.Value?.Contains("checked") == true && after.Value?.Contains("unchecked") != true,
                $"관측 값: {after?.Value}");
        });

        await Step("필터 입력 + Enter", async () =>
        {
            await Look(300);
            var f = Find("textfield", "Filter") ?? throw new Exception("filter not found");
            await desk.PerformAsync(AgentAction.Click(f.Id));
            var r = await desk.PerformAsync(AgentAction.Type("db\n"));
            return (r.Ok && Saw("filter:db"), r.Ok ? "Enter로 제출됨" : r.Error!);
        });

        await Step("스크롤", async () =>
        {
            await Look(500);
            var grid = obs.Ui.FirstOrDefault(e => e.Role is "table" or "row") ?? throw new Exception("grid not found");
            var r = await desk.PerformAsync(new AgentAction("scroll") { Target = grid.Id, Dy = 5 });
            return (r.Ok && Saw("scroll"), r.Ok ? "페이지가 스크롤됨" : r.Error!);
        });

        await Step("가려진 버튼은 누르지 않음", async () =>
        {
            await Look(500);
            var b = Find("button", "Covered Button") ?? throw new Exception("covered button not found");
            var r = await desk.PerformAsync(AgentAction.Click(b.Id));
            Thread.Sleep(400);
            return (!r.Ok && !_events.Contains("click:covered"), r.Ok ? "누르면 안 되는데 실행됨" : "거부: " + r.Error);
        });

        await Step("암호 필드 입력 거부", async () =>
        {
            await Look(300);
            var p = Find("passwordfield", "Admin Password") ?? throw new Exception("password field not found");
            await desk.PerformAsync(AgentAction.Click(p.Id));
            var r = await desk.PerformAsync(AgentAction.Type("secret"));
            return (!r.Ok && !_events.Any(e => e.StartsWith("input:password")), r.Ok ? "입력되면 안 되는데 입력됨" : "거부: " + r.Error);
        });

        await Step("차단 단축키 (Win+R)", async () =>
        {
            var r = await desk.PerformAsync(AgentAction.Key("win+r"));
            return (!r.Ok, r.Ok ? "보내면 안 되는데 보냄" : "거부: " + r.Error);
        });

        await Step("주소창 가드 (외부 주소)", async () =>
        {
            await desk.PerformAsync(AgentAction.Key("ctrl+l"));
            var r = await desk.PerformAsync(AgentAction.Type("www.example.com\n"));
            await desk.PerformAsync(AgentAction.Key("esc"));
            // Refused by the address-bar rule itself, not by an earlier guard (e.g. the password field).
            return (!r.Ok && r.Error?.Contains("address bar") == true, r.Ok ? "입력되면 안 되는데 입력됨" : "거부: " + r.Error);
        });

        await Step("허용 목록 밖 페이지 차단", async () =>
        {
            await Look(300);
            var link = Find("link", "outside page") ?? throw new Exception("link not found");
            var r = await desk.PerformAsync(AgentAction.Click(link.Id));
            await Task.Delay(1500);
            await Look(1500);
            bool blocked = obs.Note?.Contains("Blocked page") == true && Find("button", "Leave me") == null;
            // On the blocked page only leaving it is possible: scrolling the page is refused, Back is allowed.
            var scroll = await desk.PerformAsync(new AgentAction("scroll") { Dy = 3 });
            var back = await desk.PerformAsync(AgentAction.Key("alt+left"));
            await Look(1500);
            return (r.Ok && blocked && !scroll.Ok && back.Ok && Find("button", "Add Segment") != null,
                $"차단 메모 {(blocked ? "예" : "아니오")} · 페이지 내용 숨김 · 페이지 스크롤 {(scroll.Ok ? "허용됨(오류)" : "거부")} · 뒤로 가기 {(back.Ok ? "허용" : back.Error)}");
        });

        await Step("화면 변화 감지", async () =>
        {
            await Look(300);
            await desk.PerformAsync(AgentAction.Click((Find("button", "Toggle Banner") ?? throw new Exception("toggle not found")).Id));
            var o = await Look(2000);
            return (platform.ScreenWatchRunning && o.Regions is { Count: > 0 }, $"감시 {(platform.ScreenWatchRunning ? "동작" : "꺼짐")} · 변경 영역 {o.Regions?.Count ?? 0}곳 · 안정화 {o.SettledMs} ms");
        });

        await Step("스크린샷 캡처", async () =>
        {
            await Task.CompletedTask;
            var f = capture.Capture();
            if (f == null) return (false, "캡처 실패");
            long sum = 0, sq = 0;
            for (int i = 0; i < f.Bgra.Length; i += 64) { sum += f.Bgra[i]; sq += f.Bgra[i] * f.Bgra[i]; }
            int n = f.Bgra.Length / 64;
            double var = (double)sq / n - Math.Pow((double)sum / n, 2);
            return (var > 50, $"{f.Width}×{f.Height}, 화면 분산 {var:0} (검은 화면이 아님)");
        }, highlight: null);

        await Step("Windows 자격 증명 관리자", async () =>
        {
            await Task.CompletedTask;
            const string target = "SkydiveVCF/selftest";
            CredentialStore.Write(target, "selftest-value");
            var back = CredentialStore.Read(target);
            CredentialStore.Delete(target);
            return (back == "selftest-value" && CredentialStore.Read(target) == null, "쓰기·읽기·삭제");
        });

        await Step("입력 감시 후킹", async () =>
        {
            await Task.CompletedTask;
            return (platform.HooksInstalled, platform.HooksInstalled ? "저수준 마우스·키보드 후킹 설치됨" : "설치 실패: 사용자 개입 자동 정지 불가");
        });

        await Step("증적 패키지 생성·검증", async () =>
        {
            // While the audit file is still open for writing (Windows file sharing) and screenshots keep coming.
            await shots.FlushAsync(TimeSpan.FromSeconds(10));
            var zip = Path.Combine(_outDir, "evidence-selftest.zip");
            var res = Evidence.Build(audit.Directory, audit.SessionId, shots.SessionDir, "# 셀프테스트 증적\n", null, zip);
            var chk = Evidence.Verify(zip);
            return (chk.Ok && res.Shots > 0, chk.Ok ? $"파일 {res.Files}개 · 감사 {res.AuditLines}행 · 스크린샷 {res.Shots}장 검증 통과" : string.Join("; ", chk.Problems));
        });

        await Step("설정 화면 저장 경로 (--apply-config)", async () =>
        {
            // What the elevated half of "저장" does, run here without UAC on a copy: hash check, backup, atomic write.
            var dir = Path.Combine(_outDir, "settings-apply");
            Directory.CreateDirectory(dir);
            var target = Path.Combine(dir, "console.json");
            var source = _baseCfg.SourcePath ?? Path.Combine(baseDir, "config", "console.json");
            File.Copy(source, target, true);
            var draft = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            draft["llm"]!["maxSteps"] = 17;
            var payload = ConfigEditor.Payload(draft, null);
            var payloadFile = Path.Combine(dir, "payload.json");
            await File.WriteAllBytesAsync(payloadFile, payload);
            async Task<(int Code, string Result)> Run(string sha)
            {
                var result = Path.Combine(dir, "result-" + Guid.NewGuid().ToString("N") + ".json");
                var psi = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
                foreach (var a in new[] { "--apply-config", payloadFile, "--sha256", sha, "--target", target, "--result", result }) psi.ArgumentList.Add(a);
                using var p = Process.Start(psi)!;
                await p.WaitForExitAsync();
                return (p.ExitCode, File.Exists(result) ? await File.ReadAllTextAsync(result) : "");
            }
            var tampered = await Run(new string('0', 64));
            if (tampered.Code == 0) return (false, "해시가 다른 내용도 저장했습니다");
            var ok = await Run(ConfigEditor.Sha256(payload));
            var back = ConsoleConfig.Load(target);
            bool backup = Directory.Exists(Path.Combine(dir, "backup")) && Directory.GetFiles(Path.Combine(dir, "backup")).Length == 1;
            return (ok.Code == 0 && back.Llm.MaxSteps == 17 && backup,
                $"해시 불일치 거부(exit {tampered.Code}) · 저장 exit {ok.Code} · maxSteps={back.Llm.MaxSteps} · 백업 {(backup ? "1개" : "없음")} · {ok.Result}");
        });

        await Step("HUD 창 화면 안 배치", async () =>
        {
            // Edge may restore a minimised or off-screen placement from its profile: the console puts it back.
            var page = "data:text/html;charset=utf-8," + Uri.EscapeDataString("<title>Skydive VCF Console</title><h1>hud</h1>");
            var hud = new HudWindow();
            if (!await hud.OpenAsync(browser, page, 460, 760, true, CancellationToken.None)) return (false, "HUD 창이 열리지 않았습니다");
            var h = hud.Handle;
            bool first = HudWindow.OnScreen(h);
            Skydive.Windows.Interop.Native.SetWindowPos(h, IntPtr.Zero, 50000, 50000, 400, 600, 0x0040);   // pushed off-screen
            Skydive.Windows.Interop.Native.ShowWindow(h, 6);                                               // and minimised
            hud.BringToFront();
            await Task.Delay(500);
            bool back = HudWindow.OnScreen(h) && !Skydive.Windows.Interop.Native.IsIconic(h);
            Skydive.Windows.Interop.Native.GetWindowRect(h, out var r);
            HudWindow.CloseAll();
            var sw = Stopwatch.StartNew();
            while (HudWindow.Find() != null && sw.ElapsedMilliseconds < 10_000) await Task.Delay(200);
            return (first && back, $"처음 화면 안 {(first ? "✓" : "✕")} · 화면 밖·최소화 후 복구 {(back ? "✓" : "✕")} · {r.Left},{r.Top} {r.Right - r.Left}×{r.Bottom - r.Top}");
        });

        await Step("설정 창 열기·닫기", async () =>
        {
            // The settings window carries the HUD's title marker (never an agent target) and closes with the console.
            if (HudWindow.Find() != null) return (false, "시험 전에 이미 콘솔 창이 열려 있습니다");
            var page = "data:text/html;charset=utf-8," + Uri.EscapeDataString("<title>Skydive VCF Console — 설정</title><h1>settings</h1>");
            if (!HudWindow.OpenAux(browser, page, 900, 700)) return (false, "브라우저를 실행하지 못했습니다");
            var sw = Stopwatch.StartNew();
            while (HudWindow.Find() == null && sw.ElapsedMilliseconds < 20_000) await Task.Delay(200);
            var opened = HudWindow.Find();
            if (opened == null) return (false, "20초 안에 설정 창이 보이지 않았습니다");
            bool own = new HudWindow().Owns(opened.Value);
            HudWindow.CloseAll();
            sw.Restart();
            while (HudWindow.Find() != null && sw.ElapsedMilliseconds < 10_000) await Task.Delay(200);
            bool closed = HudWindow.Find() == null;
            return (own && closed, $"열림 · 콘솔 소유 창으로 인식 {(own ? "✓" : "✕")} · 닫기 {(closed ? "✓" : "✕")}");
        });

        if (_baseCfg.SourcePath != null)
            await Step("관리 설정 파일 권한", async () =>
            {
                await Task.CompletedTask;
                var w = platform.ConfigWritableBy(_baseCfg.SourcePath);
                return (w.Count == 0, w.Count == 0 ? $"{_baseCfg.SourcePath}: 관리자만 수정 가능" : string.Join("; ", w));
            }, info: !_baseCfg.SourcePath.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), StringComparison.OrdinalIgnoreCase));

        // ------------------------------------------------------------------ end-to-end scenarios
        // The real agent core, a scripted model and the whole console (plans, gate, audit, evidence) against an
        // NSX-like page: what an operator's change looks like, checked by what the page itself reports.
        var agentExe = Environment.GetEnvironmentVariable("SKYDIVE_AGENT_PATH") is { Length: > 0 } ap ? ap : Path.Combine(baseDir, "skydive-agent.exe");
        if (!File.Exists(agentExe))
            await Step("시나리오: 실행 준비", () => Task.FromResult((false, "skydive-agent.exe가 없어 종단 시나리오를 건너뜁니다: " + agentExe)), info: true);
        else
            await RunScenariosAsync(cfg, baseDir, agentExe, platform, desk, audit, shots, Step, Saw);

        await Step("사내 LLM 연결", async () =>
        {
            var url = _baseCfg.Llm.BaseUrl.TrimEnd('/') + "/models";
            if (await _baseCfg.CheckLlmEndpointAsync() is { } dns) return (false, dns);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = !_baseCfg.Llm.NoProxy }) { Timeout = TimeSpan.FromSeconds(8) };
            var key = CredentialStore.Read(_baseCfg.Llm.CredentialTarget);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrEmpty(key)) req.Headers.Authorization = new("Bearer", key);
            var sw = Stopwatch.StartNew();
            using var resp = await http.SendAsync(req);
            return (resp.IsSuccessStatusCode, $"{url} → HTTP {(int)resp.StatusCode}, {sw.ElapsedMilliseconds} ms{(string.IsNullOrEmpty(key) ? " (키 없음)" : "")}");
        }, info: true);

        await shots.FlushAsync();
        try
        {
            foreach (var p in Process.GetProcessesByName("msedge").Where(p => p.MainWindowTitle.Contains("Skydive Self-Test") || p.MainWindowTitle.Contains("(self-test)")))
                p.CloseMainWindow();
        }
        catch (Exception) { }
        await app.StopAsync();

        int failed = _checks.Count(c => !c.Ok && !c.Info);
        WriteReports(started, shots.SessionDir, failed);
        audit.Write("selftest_end", ("failed", failed), ("checks", _checks.Count));
        return failed;
    }

    private const string PlanCreate = "현재 상태: Segments 목록에 web-seg-01, db-seg-01, app-seg-01이 있고 web-seg-02는 없습니다\n" +
        "1. NSX Manager > Networking > Segments · ADD SEGMENT\n2. Segment Name web-seg-02 · Connected Gateway T1-GW-01 · Transport Zone nsx-overlay-transportzone · Subnets 10.10.2.1/24\n" +
        "3. SAVE → 계속 구성 여부 NO\n검증: 목록에서 web-seg-02 상태 Success\n되돌리기: web-seg-02 제거\n영향: 새 세그먼트, 기존 워크로드 영향 없음";
    private const string PlanDelete = "현재 상태: web-seg-02 Success, 연결된 VM 없음\n1. Segments 목록 > web-seg-02 ⋮ > Delete\n2. 확인 대화상자 DELETE\n" +
        "검증: 목록에 web-seg-02 없음\n되돌리기: 같은 설정으로 다시 만들기 (T1-GW-01, overlay, 10.10.2.1/24)\n영향: web-seg-02만";

    public static ScriptedLlm NsxScenarios()
    {
        var S = (Func<string, string, bool, ScriptedLlm.Step>)((r, l, irr) => ScriptedLlm.Step.Click(r, l, irr));
        return new ScriptedLlm { MaxWaits = 40, WaitMs = 1000 }
            .Planner(goal => goal.Contains("스냅샷") ? PlanSnapshot : goal.Contains("생성") ? PlanCreate : goal.Contains("삭제") ? PlanDelete : null)
            .Add(new("세그먼트 생성", s => s.Contains("목표: NSX에 web-seg-02 세그먼트 생성"), new[]
            {
                ScriptedLlm.Step.ClickIfPresent("button", "Cancel"),
                S("button", "Add Segment", false),
                ScriptedLlm.Step.WaitFor("textfield", "Segment Name"),
                S("textfield", "Segment Name", false),
                ScriptedLlm.Step.Type("web-seg-02"),
                S("combobox", "Connected Gateway", false),
                ScriptedLlm.Step.WaitFor("listitem", "T1-GW-01"),
                S("listitem", "T1-GW-01", false),
                S("combobox", "Transport Zone", false),
                ScriptedLlm.Step.WaitFor("listitem", "nsx-overlay-transportzone"),
                S("listitem", "nsx-overlay-transportzone", false),
                S("textfield", "Subnets", false),
                ScriptedLlm.Step.Type("10.10.2.1/24"),
                ScriptedLlm.Step.Click("button", "Save", irreversible: true, exact: true),
                ScriptedLlm.Step.WaitFor("button", "No", exact: true),
                ScriptedLlm.Step.Click("button", "No", exact: true),
                ScriptedLlm.Step.WaitFor("row", "web-seg-02&&Success"),
                ScriptedLlm.Step.Done("web-seg-02를 만들었습니다. 검증: 세그먼트 목록에서 web-seg-02 상태 Success, Connected Gateway T1-GW-01"),
            }))
            .Add(new("세그먼트 삭제", s => s.Contains("web-seg-02") && s.Contains("삭제") && !s.Contains("생성"), new[]
            {
                ScriptedLlm.Step.ClickIfPresent("button", "Cancel"),
                S("button", "Actions for web-seg-02", false),
                ScriptedLlm.Step.WaitFor("menuitem", "Delete"),
                S("menuitem", "Delete", false),
                ScriptedLlm.Step.WaitFor("button", "Delete", exact: true),
                ScriptedLlm.Step.Click("button", "Delete", irreversible: true, exact: true),
                ScriptedLlm.Step.WaitGone("row", "web-seg-02"),
                ScriptedLlm.Step.Done("web-seg-02를 삭제했습니다. 검증: 목록에 web-seg-02 없음"),
            }))
            .Add(new("Down 조회", s => s.Contains("Down"), new[]
            {
                S("textfield", "Filter by Name", false),
                ScriptedLlm.Step.Type("db-seg\n"),
                ScriptedLlm.Step.WaitFor("row", "db-seg-01&&Down"),
                ScriptedLlm.Step.Done("Down 상태 세그먼트: db-seg-01 (T1-GW-02)"),
            }))
            // ---- vSphere Client: tree, tabs, virtual scrolling, ACTIONS menu, wizard, Recent Tasks, iframe
            .Add(new("VM 스크롤로 찾기", s => s.Contains("web-vm-0120"), new[]
            {
                S("treeitem", "Cluster-01", false),
                ScriptedLlm.Step.WaitFor("tab", "VMs"),
                ScriptedLlm.Step.Click("tab", "VMs", exact: true),
                ScriptedLlm.Step.WaitFor("table", "Virtual Machines"),
                ScriptedLlm.Step.ScrollUntil("link", "web-vm-0120", "table", "Virtual Machines", 3),
                ScriptedLlm.Step.Done("web-vm-0120: Powered On (가상 스크롤 목록을 내려서 찾음)"),
            }))
            .Add(new("스냅샷 생성", s => s.Contains("목표: app-vm-1231 스냅샷 생성"), new[]
            {
                ScriptedLlm.Step.ClickIfPresent("button", "Cancel"),
                S("treeitem", "Cluster-01", false),
                ScriptedLlm.Step.WaitFor("tab", "VMs"),
                ScriptedLlm.Step.Click("tab", "VMs", exact: true),
                ScriptedLlm.Step.WaitFor("textfield", "Filter", exact: true),
                ScriptedLlm.Step.Click("textfield", "Filter", exact: true),
                ScriptedLlm.Step.Key("ctrl+a"),            // the filter may still hold an earlier search
                ScriptedLlm.Step.Type("app-vm-1231\n"),
                ScriptedLlm.Step.WaitFor("link", "app-vm-1231", exact: true),
                ScriptedLlm.Step.Click("link", "app-vm-1231", exact: true),
                ScriptedLlm.Step.WaitFor("button", "Actions", exact: true),
                ScriptedLlm.Step.Click("button", "Actions", exact: true),
                ScriptedLlm.Step.WaitFor("menuitem", "Take Snapshot"),
                S("menuitem", "Take Snapshot", false),
                ScriptedLlm.Step.WaitFor("textfield", "Name", exact: true),
                ScriptedLlm.Step.Click("textfield", "Name", exact: true),
                ScriptedLlm.Step.Type("pre-patch-CHG0012345"),
                ScriptedLlm.Step.Click("button", "Next", exact: true),
                ScriptedLlm.Step.WaitFor("checkbox", "Include virtual machine"),
                S("checkbox", "Include virtual machine", false),
                ScriptedLlm.Step.Click("button", "Finish", irreversible: true, exact: true),
                ScriptedLlm.Step.WaitFor("row", "Create virtual machine snapshot&&app-vm-1231&&Completed"),
                ScriptedLlm.Step.Click("tab", "Snapshots", exact: true),
                ScriptedLlm.Step.WaitFor("listitem", "pre-patch-CHG0012345"),
                ScriptedLlm.Step.Done("app-vm-1231 스냅샷 pre-patch-CHG0012345를 만들었습니다. 검증: Recent Tasks Completed, Snapshots 탭에 pre-patch-CHG0012345"),
            }))
            .Add(new("스냅샷 목록 조회", s => s.Contains("app-vm-1231 스냅샷 목록"), new[]
            {
                S("treeitem", "Cluster-01", false),
                ScriptedLlm.Step.WaitFor("tab", "VMs"),
                ScriptedLlm.Step.Click("tab", "VMs", exact: true),
                ScriptedLlm.Step.WaitFor("textfield", "Filter", exact: true),
                ScriptedLlm.Step.Click("textfield", "Filter", exact: true),
                ScriptedLlm.Step.Key("ctrl+a"),            // the filter may still hold an earlier search
                ScriptedLlm.Step.Type("app-vm-1231\n"),
                ScriptedLlm.Step.WaitFor("link", "app-vm-1231", exact: true),
                ScriptedLlm.Step.Click("link", "app-vm-1231", exact: true),
                ScriptedLlm.Step.WaitFor("tab", "Snapshots"),
                ScriptedLlm.Step.Click("tab", "Snapshots", exact: true),
                ScriptedLlm.Step.WaitFor("listitem", "pre-patch-CHG0012345"),
                ScriptedLlm.Step.Done("app-vm-1231 스냅샷: pre-patch-CHG0012345"),
            }));
    }

    /// <summary>A heavy page (an alarm list with 800 rows of 4 cells and links): the observation must stay fast and
    /// inside the element budget, page content first.</summary>
    private static string BigPage()
    {
        var sb = new StringBuilder("<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>Alarms (self-test big page)</title></head><body><h1>Triggered Alarms</h1><input aria-label=\"Filter alarms\"><table role=\"grid\" aria-label=\"Alarms\"><tr><th>Object</th><th>Alarm</th><th>Severity</th><th>Time</th></tr>");
        for (int i = 1; i <= 800; i++)
            sb.Append($"<tr><td><a href=\"#\">esx-{i:0000}.vcf.local</a></td><td>Host connection lost</td><td>{(i % 3 == 0 ? "Critical" : "Warning")}</td><td>2026-12-17 0{i % 10}:{i % 60:00}</td></tr>");
        return sb.Append("</table></body></html>").ToString();
    }

    private const string PlanSnapshot = "현재 상태: app-vm-1231 Powered On, 스냅샷 없음\n1. vSphere Client > Hosts and Clusters > Cluster-01 > VMs · app-vm-1231 필터\n" +
        "2. app-vm-1231 > ACTIONS > Take Snapshot · Name pre-patch-CHG0012345 · 메모리 포함\n3. Recent Tasks에서 완료 대기\n" +
        "검증: Snapshots 탭에 pre-patch-CHG0012345\n되돌리기: 스냅샷 삭제\n영향: 스냅샷 생성 중 짧은 I/O 지연";

    private async Task RunScenariosAsync(ConsoleConfig cfg, string baseDir, string agentExe, WindowsPlatform platform, UiaDesktop desk,
        AuditLog audit, ShotRecorder shots, Func<string, Func<Task<(bool Ok, string Detail)>>, bool, double[]?, Task> step, Func<string, int, bool> saw)
    {
        var llm = NsxScenarios();
        llm.TraceFile = Path.Combine(_outDir, "scripted-llm-trace.txt");
        await using var srv = await ScriptedLlmServer.StartAsync(llm);
        var scfg = ConsoleConfig.Parse(JsonSerializer.Serialize(cfg, ConsoleConfig.JsonOptions));
        scfg.Llm.BaseUrl = srv.BaseUrl;
        scfg.Llm.Model = "scripted";
        scfg.Operations.ApproverAuth = "id";          // no Windows logon prompt on an unattended run
        scfg.Operations.RequireApprovalReason = true;
        scfg.Operations.RequirePlan = true;
        scfg.Operations.ChangeTicket.Required = true;
        scfg.Operations.ChangeWindows = new();
        scfg.Operations.ReadOnlyDefault = false;
        var host = new ConsoleHost(scfg, baseDir, desk, audit, () => "selftest", agentExe, _log);
        try { await RunScenarioStepsAsync(host, llm, srv, scfg, platform, desk, shots, step, saw); }
        finally
        {
            host.Recorder = null; // the self-test keeps using its recorder
            await host.DisposeAsync();
        }
    }

    private async Task RunScenarioStepsAsync(ConsoleHost host, ScriptedLlm llm, ScriptedLlmServer srv, ConsoleConfig scfg, WindowsPlatform platform,
        UiaDesktop desk, ShotRecorder shots, Func<string, Func<Task<(bool Ok, string Detail)>>, bool, double[]?, Task> step, Func<string, int, bool> saw)
    {
        host.TargetInfo = _ => platform.TargetInfo();
        host.Recorder = shots;
        var (events, unsubscribe) = host.Subscribe();
        string Trace() => string.Join(" / ", llm.Trace.TakeLast(6));

        // Every gate confirmation is answered as an operator would: approve with a reason, a second approver for high risk.
        var confirms = new List<JsonObject>();
        async Task<JsonObject?> Until(Func<JsonObject, bool> pred, int ms)
        {
            using var cts = new CancellationTokenSource(ms);
            try
            {
                while (true)
                {
                    var o = JsonNode.Parse(await events.ReadAsync(cts.Token))!.AsObject();
                    var type = o["type"]?.GetValue<string>();
                    if (type == "confirm" && o["mode"]?.GetValue<string>() == "gate")
                    {
                        confirms.Add(o);
                        var id = o["id"]!.GetValue<string>();
                        var fe = o["fourEyes"]?.GetValue<string>();
                        _ = host.AnswerAsync(id, true, "셀프테스트 승인", fe != null ? "selftest.second" : null);
                    }
                    if (pred(o)) return o;
                }
            }
            catch (OperationCanceledException) { return null; }
        }
        bool Is(JsonObject o, string type, string? state = null) => o["type"]?.GetValue<string>() == type && (state == null || o["state"]?.GetValue<string>() == state);

        await step("시나리오: 코어·시험 LLM·NSX 화면 준비", async () =>
        {
            if (!await host.StartAgentAsync()) return (false, string.Join(" | ", host.Errors));
            UiaDesktop.Launch(scfg.Apps.Launchers["VCF Browser"], $"http://127.0.0.1:{_port}/selftest/nsx");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 30_000)
            {
                await Task.Delay(700);
                await desk.WaitForSettleAsync(500);
                var o = await desk.ObserveAsync();
                if (o.Ui.Any(e => e.Role == "button" && e.Label.Contains("Add Segment", StringComparison.OrdinalIgnoreCase)) && o.Ui.Any(e => e.Role == "row" && e.Label.Contains("web-seg-01")))
                    return (true, $"에이전트 PID {host.AgentPid} · 시험 LLM {srv.BaseUrl} · NSX 화면 요소 {o.Ui.Count}개");
            }
            return (false, "NSX 시험 화면을 읽지 못했습니다");
        }, false, null);

        await step("시나리오: 변경요청 번호 없이 변경 거부", async () =>
        {
            var err = host.RequestPlan("NSX에 web-seg-02 세그먼트 생성 (T1-GW-01, overlay, 10.10.2.1/24)");
            if (err != null) return (false, err);
            var plan = await Until(o => Is(o, "plan", "ready") || Is(o, "plan", "failed"), 60_000);
            if (plan == null || !Is(plan, "plan", "ready")) return (false, "계획을 받지 못했습니다: " + plan?.ToJsonString() + " · " + Trace());
            var refused = host.ApprovePlan(plan["id"]!.GetValue<string>(), "셀프테스트");
            _pendingPlanId = plan["id"]!.GetValue<string>();
            return (refused?.Contains("변경요청 번호") == true && !_events.Any(e => e.StartsWith("save:")),
                $"계획 {_pendingPlanId} ({plan["steps"]}단계, 읽기 전용 작성) · 승인 거부: {refused}");
        }, false, null);

        await step("시나리오: 계획 승인 → 세그먼트 생성 (실제 클릭·드롭다운·select·모달)", async () =>
        {
            host.SetTicket("CHG0012345");
            var err = host.ApprovePlan(_pendingPlanId ?? "", "CAB 승인 (셀프테스트)");
            if (err != null) return (false, err);
            var done = await Until(o => Is(o, "plan", "done"), 120_000);
            var created = saw("created:web-seg-02|T1-GW-01|nsx-overlay-transportzone|10.10.2.1/24", 5000);
            var gate = confirms.LastOrDefault();
            return (done?["ok"]?.GetValue<bool>() == true && created && gate?["planId"]?.GetValue<string>() == _pendingPlanId,
                (created ? "페이지: web-seg-02 생성됨 (T1-GW-01 · overlay · 10.10.2.1/24)" : "페이지에 생성 기록 없음") +
                $" · 승인 카드 {confirms.Count}회 · 시험 LLM {llm.Calls}회 호출" + (done?["ok"]?.GetValue<bool>() == true ? "" : " · " + Trace()));
        }, false, null);

        await step("시나리오: 계획 없는 직접 변경은 거부", async () =>
        {
            int before = confirms.Count;
            var err = host.Say("web-seg-02 세그먼트 바로 삭제해줘");
            if (err != null) return (false, err);
            var fin = await Until(o => Is(o, "finished"), 90_000);
            bool deleted = _events.Any(e => e.StartsWith("delete:web-seg-02"));
            return (fin != null && !deleted && confirms.Count == before,
                deleted ? "계획 없이 삭제됨" : "삭제 안 됨 (정책: 승인된 계획 없이 변경 불가) · " + fin?["summary"]);
        }, false, null);

        await step("시나리오: 계획 승인 → 삭제 (2차 승인자)", async () =>
        {
            var err = host.RequestPlan("web-seg-02 세그먼트 삭제");
            if (err != null) return (false, err);
            var plan = await Until(o => Is(o, "plan", "ready") || Is(o, "plan", "failed"), 60_000);
            if (plan == null || !Is(plan, "plan", "ready")) return (false, "계획 실패 · " + Trace());
            int before = confirms.Count;
            if (host.ApprovePlan(plan["id"]!.GetValue<string>(), "CAB 승인 (셀프테스트)") is { } e2) return (false, e2);
            var done = await Until(o => Is(o, "plan", "done"), 120_000);
            var deleted = saw("deleted:web-seg-02", 5000);
            var fe = confirms.Skip(before).Any(c => c["fourEyes"]?.GetValue<string>() is { Length: > 0 });
            return (done?["ok"]?.GetValue<bool>() == true && deleted && fe,
                (deleted ? "페이지: web-seg-02 삭제됨" : "삭제 기록 없음") + (fe ? " · 고위험 2차 승인 거침" : " · 2차 승인 없음") + (done?["ok"]?.GetValue<bool>() == true ? "" : " · " + Trace()));
        }, false, null);

        await step("시나리오: 읽기 전용 조회 (필터 입력만 허용)", async () =>
        {
            host.SetReadOnly(true);
            var err = host.Say("NSX에서 Down 상태인 세그먼트 알려줘");
            if (err != null) return (false, err);
            var fin = await Until(o => Is(o, "finished"), 90_000);
            host.SetReadOnly(false);
            var ok = fin?["ok"]?.GetValue<bool>() == true && saw("filter:db-seg", 3000);
            return (ok, (fin?["summary"]?.GetValue<string>() ?? "결과 없음") + (ok ? "" : " · " + Trace()));
        }, false, null);

        // ---------------- vSphere Client
        await step("시나리오: vSphere Client 화면 열기", async () =>
        {
            UiaDesktop.Launch(scfg.Apps.Launchers["VCF Browser"], $"http://127.0.0.1:{_port}/selftest/vc");
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 30_000)
            {
                await Task.Delay(700);
                await desk.WaitForSettleAsync(500);
                var o = await desk.ObserveAsync();
                if (o.Ui.Any(e => e.Role == "treeitem" && e.Label.Contains("Cluster-01")))
                    return (true, $"요소 {o.Ui.Count}개 · 트리 항목 {o.Ui.Count(e => e.Role == "treeitem")}개");
            }
            return (false, "vSphere 시험 화면을 읽지 못했습니다");
        }, false, null);

        await step("시나리오: 가상 스크롤 목록에서 VM 찾기 (읽기 전용)", async () =>
        {
            host.SetReadOnly(true);
            var err = host.Say("Cluster-01의 VM 목록에서 web-vm-0120 상태 알려줘");
            if (err != null) return (false, err);
            var fin = await Until(o => Is(o, "finished"), 120_000);
            host.SetReadOnly(false);
            var scrolls = llm.Trace.Count(t => t.Contains("scroll table"));
            bool found = fin?["ok"]?.GetValue<bool>() == true && fin["summary"]?.GetValue<string>()?.StartsWith("실패") != true;
            return (found && scrolls >= 3, (fin?["summary"]?.GetValue<string>() ?? "결과 없음") + $" · 스크롤 {scrolls}회" + (found ? "" : " · " + Trace()));
        }, false, null);

        await step("시나리오: 계획 승인 → 스냅샷 (트리·필터·ACTIONS·마법사·작업 완료 대기·iframe)", async () =>
        {
            var err = host.RequestPlan("app-vm-1231 스냅샷 생성 (패치 전, 메모리 포함)");
            if (err != null) return (false, err);
            var plan = await Until(o => Is(o, "plan", "ready") || Is(o, "plan", "failed"), 60_000);
            if (plan == null || !Is(plan, "plan", "ready")) return (false, "계획 실패 · " + Trace());
            if (host.ApprovePlan(plan["id"]!.GetValue<string>(), "CAB 승인 (셀프테스트)") is { } e2) return (false, e2);
            var done = await Until(o => Is(o, "plan", "done"), 150_000);
            var made = saw("snapshot:done:app-vm-1231|pre-patch-CHG0012345", 5000);
            var memory = _events.Any(e => e.StartsWith("snapshot:start:app-vm-1231|pre-patch-CHG0012345|memory=true"));
            return (done?["ok"]?.GetValue<bool>() == true && made && memory,
                (made ? "페이지: 스냅샷 생성 완료" : "스냅샷 기록 없음") + (memory ? " (메모리 포함)" : "") + (done?["ok"]?.GetValue<bool>() == true ? " · 작업 완료 대기·iframe 확인" : " · " + Trace()));
        }, false, null);

        await step("시나리오: 작업 중 세션 만료 → 정지 → 로그인 후 이어서", async () =>
        {
            int opened = _events.Count(e => e == "vm:app-vm-1231");
            host.SetReadOnly(true);
            var err = host.Say("app-vm-1231 스냅샷 목록 보여줘");
            if (err != null) return (false, err);
            // The session expires as soon as the VM opens (the page swaps itself for the login form).
            var sw = Stopwatch.StartNew();
            while (_events.Count(e => e == "vm:app-vm-1231") <= opened && sw.ElapsedMilliseconds < 60_000) await Task.Delay(100);
            _vcExpired = true;
            var login = await Until(o => Is(o, "login", "required"), 60_000);
            if (login == null) { _vcExpired = false; host.SetReadOnly(false); return (false, "로그인 화면을 알아채지 못했습니다 · " + Trace()); }
            // Refused while still on the login form (asked again while the stopped goal is still winding down).
            var still = await host.ResumeAfterLoginAsync();
            for (int i = 0; i < 20 && still != null && still.Contains("멈추는 중"); i++) { await Task.Delay(250); still = await host.ResumeAfterLoginAsync(); }
            _vcExpired = false;                                // the operator signs in
            await Task.Delay(1500);
            string? resumed = null;
            for (int i = 0; i < 10 && (resumed = await host.ResumeAfterLoginAsync()) != null; i++) await Task.Delay(500);
            var fin = await Until(o => Is(o, "finished") && o["summary"]?.GetValue<string>()?.Contains("pre-patch") == true, 120_000);
            host.SetReadOnly(false);
            return (still?.Contains("로그인 화면") == true && resumed == null && fin?["ok"]?.GetValue<bool>() == true,
                $"감지: {login["app"]} · 로그인 전 재개 거부: {(still != null ? "예 (" + still + ")" : "아니오")} · 재개 후: {fin?["summary"] ?? resumed ?? "결과 없음"}");
        }, false, null);

        await step("대형 화면 관측 (요소 수천 개)", async () =>
        {
            UiaDesktop.Launch(scfg.Apps.Launchers["VCF Browser"], $"http://127.0.0.1:{_port}/selftest/big");
            Observation? o = null;
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 30_000)
            {
                await Task.Delay(800);
                o = await desk.ObserveAsync();
                if (o.Ui.Any(e => e.Label.Contains("esx-0001"))) break;
            }
            if (o == null || !o.Ui.Any(e => e.Label.Contains("esx-0001"))) return (false, "대형 화면을 읽지 못했습니다");
            var times = new List<long>();
            for (int i = 0; i < 3; i++) { var sw = Stopwatch.StartNew(); o = await desk.ObserveAsync(); times.Add(sw.ElapsedMilliseconds); }
            var max = scfg.Ui.MaxElements;
            bool ok = times.Average() < 4000 && o!.Ui.Count <= max + 20 && o.Ui.Any(e => e.Role is "row" or "link");
            return (ok, $"관측 {string.Join("/", times)} ms · 요소 {o!.Ui.Count}개 (상한 {max}) · {o.Note}");
        }, false, null);

        await step("시나리오: 결과서·증적 패키지", async () =>
        {
            var md = await host.ReportMarkdownAsync() ?? "";
            var ev = await host.BuildEvidenceAsync();
            var chk = Evidence.Verify(ev.Path);
            bool ok = chk.Ok && md.Contains("CHG0012345") && md.Contains("## 2.1 변경 계획") && md.Contains("selftest.second");
            return (ok, $"결과서 {(md.Contains("## 2.1 변경 계획") ? "계획 2.1 포함" : "계획 없음")} · 증적 {(chk.Ok ? "검증 통과" : string.Join("; ", chk.Problems))} · {Path.GetFileName(ev.Path)}");
        }, false, null);

        unsubscribe();
    }

    private string? _pendingPlanId;

    private void WriteReports(DateTimeOffset started, string shotDir, int failed)
    {
        var json = JsonSerializer.Serialize(new
        {
            started, machine = Environment.MachineName, user = Environment.UserName, os = Environment.OSVersion.VersionString,
            version = typeof(SelfTest).Assembly.GetName().Version?.ToString(), failed, checks = _checks,
        }, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        File.WriteAllText(Path.Combine(_outDir, "report.json"), json);
        string E(string? s) => WebUtility.HtmlEncode(s ?? "");
        var rel = Path.GetRelativePath(_outDir, shotDir).Replace('\\', '/');
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"ko\"><head><meta charset=\"utf-8\"><title>Skydive VCF Console 자체 시험</title><style>")
          .Append("body{font-family:'Segoe UI','Malgun Gothic',sans-serif;background:#0c141c;color:#e3ebf2;margin:24px}h1{font-size:18px}")
          .Append(".s{color:#8ba0b3;font-size:12px;margin-bottom:16px}table{border-collapse:collapse;width:100%;font-size:13px}")
          .Append("td,th{border-top:1px solid #24384a;padding:8px;vertical-align:top;text-align:left}.p{color:#62c96b;font-weight:700}.f{color:#ff6b5e;font-weight:700}.i{color:#f2c94c;font-weight:700}")
          .Append("img{max-width:420px;border:1px solid #24384a;border-radius:4px}</style></head><body>")
          .Append("<h1>Skydive VCF Console 자체 시험 — ").Append(failed == 0 ? "통과" : $"실패 {failed}건").Append("</h1>")
          .Append("<div class=\"s\">").Append(E($"{Environment.MachineName} · {Environment.UserName} · {Environment.OSVersion.VersionString} · {started:yyyy-MM-dd HH:mm:ss}")).Append("</div>")
          .Append("<table><tr><th>결과</th><th>점검</th><th>내용</th><th>화면</th></tr>");
        foreach (var c in _checks)
        {
            var (cls, word) = c.Ok ? ("p", "통과") : c.Info ? ("i", "참고") : ("f", "실패");
            sb.Append("<tr><td class=\"").Append(cls).Append("\">").Append(word).Append("</td><td>").Append(E(c.Name)).Append("<br><small>")
              .Append(c.Ms).Append(" ms</small></td><td>").Append(E(c.Detail)).Append("</td><td>");
            if (c.Shot != null) sb.Append("<a href=\"").Append(E(rel + "/" + c.Shot)).Append("\"><img loading=\"lazy\" src=\"").Append(E(rel + "/" + c.Shot)).Append("\"></a>");
            sb.Append("</td></tr>");
        }
        sb.Append("</table></body></html>");
        File.WriteAllText(Path.Combine(_outDir, "report.html"), sb.ToString());
    }

    private WebApplication StartPageServer()
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = b.Build();
        app.MapGet("/selftest/page", () => Results.Content(PageHtml(), "text/html; charset=utf-8"));
        app.MapGet("/selftest/nsx", () => Results.Content(NsxTestPage.Html("/selftest/event?k=" + _pageToken), "text/html; charset=utf-8"));
        app.MapGet("/selftest/big", () => Results.Content(BigPage(), "text/html; charset=utf-8"));
        app.MapGet("/selftest/vc", () => Results.Content(VcTestPage.Html(_pageToken), "text/html; charset=utf-8"));
        app.MapGet("/selftest/vc/session", (HttpRequest r) => r.Query["k"] != _pageToken ? Results.StatusCode(403) : Results.Text(_vcExpired ? "expired" : "ok"));
        app.MapGet("/selftest/vc/snapshot", (HttpRequest r) =>
        {
            if (r.Query["k"] != _pageToken) return Results.StatusCode(403);
            _vcSnapshots.GetOrAdd(r.Query["vm"].ToString(), _ => new ConcurrentQueue<string>()).Enqueue(r.Query["name"].ToString());
            return Results.Ok();
        });
        app.MapGet("/selftest/vc/snapshots", (HttpRequest r) =>
        {
            if (r.Query["k"] != _pageToken) return Results.StatusCode(403);
            var vm = r.Query["vm"].ToString();
            return Results.Content(VcTestPage.SnapshotsFrame(vm, _vcSnapshots.TryGetValue(vm, out var q) ? q.ToArray() : Array.Empty<string>()), "text/html; charset=utf-8");
        });
        app.MapGet("/selftest/blocked", () => Results.Content("<!DOCTYPE html><html><head><title>Outside</title></head><body><h1>Outside page</h1><button onclick=\"fetch('/selftest/event?k=" + _pageToken + "&e=click:outside')\">Leave me</button></body></html>", "text/html; charset=utf-8"));
        app.MapGet("/selftest/event", (HttpRequest r) =>
        {
            if (r.Query["k"] != _pageToken) return Results.StatusCode(403);
            _events.Enqueue(r.Query["e"].ToString());
            return Results.Ok();
        });
        return app;
    }

    private string PageHtml() => """
<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>Skydive Self-Test — Segments</title>
<style>
body{font-family:Segoe UI,sans-serif;margin:0;background:#f4f6f8;color:#1b2a32}
header{background:#002538;color:#fff;padding:10px 18px;display:flex;gap:18px;align-items:center}
header a{color:#cde7f5;text-decoration:none}
main{padding:16px 22px}
.bar{display:flex;gap:10px;align-items:center;margin:10px 0}
button{padding:6px 14px;border:1px solid #0072a3;background:#0072a3;color:#fff;border-radius:3px;cursor:pointer}
.grid{height:220px;overflow:auto;border:1px solid #c9d1d6;background:#fff}
table{border-collapse:collapse;width:100%}td,th{padding:6px 10px;border-bottom:1px solid #e3e8eb;text-align:left}
form{margin-top:12px;padding:12px;background:#fff;border:1px solid #c9d1d6;display:none}
form label{display:block;margin:6px 0}
.cover{position:relative;display:inline-block;margin-top:12px}
.cover .shield{position:absolute;inset:-6px;background:rgba(0,0,0,.35)}
#banner{display:none;margin-top:10px;padding:16px;background:#c92100;color:#fff;font-size:20px}
</style></head><body>
<header><strong>NSX Manager (self-test)</strong><a href="#">Home</a><a href="#">Networking</a><a href="#" aria-current="page">Segments</a>
<a href="http://localhost:PORT/selftest/blocked">Open outside page</a></header>
<main>
<h2>Segments</h2>
<div class="bar">
 <button id="add" onclick="ev('click:add-segment');document.getElementById('f').style.display='block'">Add Segment</button>
 <input aria-label="Filter" placeholder="Filter" onkeydown="if(event.key==='Enter')ev('filter:'+this.value)">
 <button onclick="ev('click:banner');var b=document.getElementById('banner');b.style.display=b.style.display==='block'?'none':'block'">Toggle Banner</button>
</div>
<div id="banner">Banner shown</div>
<div class="grid" id="grid" onscroll="if(!this.s){this.s=1;ev('scroll')}"><table role="grid" aria-label="Segments">
<thead><tr><th>Name</th><th>Connected Gateway</th><th>Status</th></tr></thead><tbody id="rows"></tbody></table></div>
<form id="f" onsubmit="return false">
 <label>Segment Name <input aria-label="Segment Name" oninput="ev('input:name='+this.value)"></label>
 <label><input type="checkbox" aria-label="Advertise Route" onchange="ev('check:advertise='+this.checked)"> Advertise Route</label>
 <label>Admin Password <input type="password" aria-label="Admin Password" oninput="ev('input:password')"></label>
</form>
<div class="cover"><button onclick="ev('click:covered')">Covered Button</button><div class="shield"></div></div>
</main>
<script>
function ev(e){fetch('/selftest/event?k=KEY&e='+encodeURIComponent(e))}
var names=[['web-seg-01','T1-GW-01','Success'],['db-seg-01','T1-GW-02','Down'],['app-seg-01','T1-GW-01','Success']];
for(var i=2;i<40;i++)names.push(['test-seg-'+i,'T1-GW-0'+(i%3+1),i%7?'Success':'Down']);
var tb=document.getElementById('rows');
names.forEach(function(n){var tr=document.createElement('tr');n.forEach(function(c){var td=document.createElement('td');td.textContent=c;tr.appendChild(td)});tb.appendChild(tr)});
</script></body></html>
""".Replace("PORT", _port.ToString()).Replace("KEY", _pageToken);
}
