using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Skydive.Policy;

/// <summary>
/// The console's settings: one JSON file, managed by the administrator. Resolution order:
/// <c>--config</c>, then <c>%ProgramData%\SkydiveVCF\console.json</c>, then <c>config\console.json</c> next to the
/// executable. The console never reads LLM settings from environment variables or a user-writable location
/// when the managed file exists, so a user process cannot point it at another server.
/// </summary>
public sealed class ConsoleConfig
{
    public const string ProductDir = "SkydiveVCF";

    public LlmSection Llm { get; set; } = new();
    public SttSection Stt { get; set; } = new();
    public NetworkSection Network { get; set; } = new();
    public ProfileSection Profile { get; set; } = new();
    public AppsSection Apps { get; set; } = new();
    public WatchSection Watch { get; set; } = new();
    public AuditSection Audit { get; set; } = new();
    public RecordingSection Recording { get; set; } = new();
    public OperationsSection Operations { get; set; } = new();
    public IntegrationsSection Integrations { get; set; } = new();
    public UiSection Ui { get; set; } = new();
    public List<ConsoleEndpoint> Endpoints { get; set; } = new();
    public List<Runbook> Runbooks { get; set; } = new();

    /// <summary>Where this config was loaded from (not serialised).</summary>
    [JsonIgnore] public string? SourcePath { get; set; }

    public sealed class LlmSection
    {
        public string BaseUrl { get; set; } = "https://pais.vcf.local/v1";
        public string Model { get; set; } = "qwen4-35b-a3b";
        /// <summary>openai (/chat/completions) or anthropic (/messages).</summary>
        public string Api { get; set; } = "openai";
        /// <summary>none | low | high; empty = server default (slow on reasoning models).</summary>
        public string ReasoningEffort { get; set; } = "low";
        /// <summary>PEM bundle of the internal CA that signed the LLM endpoint's certificate.</summary>
        public string CaFile { get; set; } = "";
        /// <summary>Talk to the LLM directly even when the machine has a proxy configured.</summary>
        public bool NoProxy { get; set; } = true;
        /// <summary>Allow the key over plain http to a non-loopback host (an isolated segment only).</summary>
        public bool AllowInsecureHttp { get; set; }
        /// <summary>Attach JPEG crops of changed screen regions (vision models only).</summary>
        public bool SendScreenshot { get; set; }
        public int MaxSteps { get; set; } = 30;
        public int MaxTokens { get; set; } = 1024;
        public int ContextChars { get; set; } = 120_000;
        public int SettleMaxMs { get; set; } = 4000;
        /// <summary>Windows Credential Manager target that holds the API key.</summary>
        public string CredentialTarget { get; set; } = "SkydiveVCF/llm-api-key";
    }

    public sealed class SttSection
    {
        /// <summary>OpenAI-compatible base URL with /audio/transcriptions (e.g. a Whisper model on PAIS). Empty = voice off.</summary>
        public string BaseUrl { get; set; } = "";
        public string Model { get; set; } = "whisper-large-v3";
        public string Language { get; set; } = "ko";
        /// <summary>Credential target of the STT key; empty = the LLM key.</summary>
        public string CredentialTarget { get; set; } = "";
    }

    public sealed class NetworkSection
    {
        /// <summary>Pages the agent may read and act on (browser address). Everything else is refused.</summary>
        public List<string> AllowedHosts { get; set; } = new() { ".vcf.local", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16" };
        /// <summary>Refuse when a browser's address cannot be read (fail closed).</summary>
        public bool BlockUnknownBrowserHosts { get; set; } = true;
        /// <summary>The LLM endpoint must be an internal address (checked at start-up, DNS included).</summary>
        public bool RequirePrivateLlm { get; set; } = true;
        /// <summary>Extra LLM hosts accepted as internal even if they resolve elsewhere (e.g. a reverse proxy).</summary>
        public List<string> LlmHosts { get; set; } = new();
    }

    public sealed class ProfileSection
    {
        public string PromptFile { get; set; } = @"profiles\vcf-ans.prompt.md";
        public string RiskyWordsFile { get; set; } = @"profiles\vcf-ans.risky.txt";
    }

    public sealed class AppsSection
    {
        /// <summary>Process names (without .exe) the agent may observe and drive.</summary>
        public List<string> AllowedProcesses { get; set; } = new() { "msedge", "chrome" };
        /// <summary>Process names treated as web browsers (address checked against the allowlist).</summary>
        public List<string> BrowserProcesses { get; set; } = new() { "msedge", "chrome", "firefox", "brave" };
        /// <summary>Added to <see cref="AppPolicy.AlwaysBlocked"/>, which cannot be removed.</summary>
        public List<string> ExtraBlockedProcesses { get; set; } = new();
        /// <summary>Names the agent may open with open_app. Nothing else can be started.</summary>
        public Dictionary<string, Launcher> Launchers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed class Launcher
    {
        public string Path { get; set; } = "";
        public List<string> Args { get; set; } = new();
        public List<string> Aliases { get; set; } = new();
    }

    public sealed class WatchSection
    {
        public bool ScreenWatch { get; set; } = true;
        public int Fps { get; set; } = 4;
    }

    public sealed class AuditSection
    {
        public bool Enabled { get; set; } = true;
        public string Dir { get; set; } = @"%ProgramData%\SkydiveVCF\audit";
        /// <summary>Real-time copy of every audit record to a SIEM: udp://host:514 or tcp://host:601. Empty = off.</summary>
        public string Syslog { get; set; } = "";
        /// <summary>Regexes masked in audit, syslog, HUD and reports. Empty list = the built-in set (주민번호, 카드번호, secrets).</summary>
        public List<string> RedactPatterns { get; set; } = new();
        /// <summary>Record typed text verbatim. Off: only its length (password fields are never typed anyway).</summary>
        public bool LogTypedText { get; set; }
    }

    /// <summary>Operating rules on top of the confirm gate.</summary>
    /// <summary>Other agents that may hand work to this console (Claude Code over MCP, as in skydive-tandem).</summary>
    public sealed class IntegrationsSection
    {
        public ClaudeCodeSection ClaudeCode { get; set; } = new();
    }

    public sealed class ClaudeCodeSection
    {
        /// <summary>Accept jobs from Claude Code (SkydiveVcf.exe --mcp, registered with --mcp-setup). Off by default.</summary>
        public bool Enabled { get; set; }
        /// <summary>Jobs may change things (the console's gates and approvals still apply). false = every job is read-only
        /// and changes go through plans that a person approves in the HUD.</summary>
        public bool AllowChanges { get; set; }
        /// <summary>Jobs may ask for a change plan (written read-only; a person approves it in the HUD).</summary>
        public bool AllowPlans { get; set; } = true;
        /// <summary>Return screenshots to Claude Code. Off: screen images would leave the internal network with the
        /// prompt to Claude's model; results stay text (masked like the audit log).</summary>
        public bool Screenshots { get; set; }
        /// <summary>Longest a job may run, approvals included (seconds).</summary>
        public int MaxJobSec { get; set; } = 900;
    }

    public sealed class OperationsSection
    {
        /// <summary>Start in read-only mode (inspection only; the HUD can switch it).</summary>
        public bool ReadOnlyDefault { get; set; }
        /// <summary>When changes may be approved, e.g. "Mon-Fri 22:00-06:00", "Sat 00:00-24:00". Empty = always.</summary>
        public List<string> ChangeWindows { get; set; } = new();
        /// <summary>An approval needs a written reason (kept in the audit trail).</summary>
        public bool RequireApprovalReason { get; set; } = true;
        /// <summary>Actions containing these words need a second approver's ID besides the operator.</summary>
        public List<string> FourEyesWords { get; set; } = new()
        {
            "power off", "shut down", "shutdown", "reboot", "restart", "delete", "remove", "decommission", "destroy",
            "upgrade", "remediate", "publish", "evacuate", "전원 끄기", "종료", "재부팅", "재시작", "삭제", "제거", "폐기", "업그레이드",
        };
        /// <summary>How the second approver is checked: windows = their own Windows logon in the system credential
        /// dialog (LogonUser; recommended), id = a typed ID (procedural record only).</summary>
        public string ApproverAuth { get; set; } = "windows";
        /// <summary>Windows group the second approver must belong to (e.g. BANK\VCF-Approvers); empty = any account.</summary>
        public string ApproverGroup { get; set; } = "";
        /// <summary>Stop a goal that runs longer than this (seconds); 0 = no limit.</summary>
        public int GoalTimeoutSec { get; set; } = 600;
        /// <summary>Stop a goal after this many executed actions; 0 = no limit.</summary>
        public int MaxActionsPerGoal { get; set; } = 80;
        /// <summary>Run queued commands one after another; stop the queue when one does not finish successfully.</summary>
        public bool StopQueueOnFailure { get; set; } = true;
        /// <summary>Changes only through an approved plan: a change command first produces a read-only plan,
        /// the operator approves it, and only that run may pass the change gate.</summary>
        public bool RequirePlan { get; set; }
        /// <summary>Change request (ITSM ticket) the work belongs to.</summary>
        public ChangeTicketSection ChangeTicket { get; set; } = new();
    }

    public sealed class ChangeTicketSection
    {
        /// <summary>No change may be approved (gate or plan) without a ticket number set for the session.</summary>
        public bool Required { get; set; }
        /// <summary>Format of the ticket number (regular expression), e.g. ^CHG\d{7}$ for ServiceNow.</summary>
        public string Pattern { get; set; } = @"^[A-Za-z]{2,8}-?\d{3,12}$";
        /// <summary>What the HUD calls it.</summary>
        public string Label { get; set; } = "변경요청 번호";
    }

    /// <summary>Screenshot trail: a picture of every step, linked from the audit log in timeline order.</summary>
    public sealed class RecordingSection
    {
        public bool Enabled { get; set; } = true;
        /// <summary>window = only the window the agent works in (HUD blanked); screen = the whole virtual desktop.</summary>
        public string Scope { get; set; } = "window";
        /// <summary>Folder; empty = "shots" inside the audit folder (same ACL: users add, cannot delete).</summary>
        public string Dir { get; set; } = "";
        public int MaxWidth { get; set; } = 1600;
        public int Quality { get; set; } = 60;
        /// <summary>Picture before each action with its target outlined (in addition to every observation).</summary>
        public bool BeforeEachAction { get; set; } = true;
    }

    public sealed class UiSection
    {
        public string Hotkey { get; set; } = "ctrl+alt+space";
        public int MaxElements { get; set; } = 250;
        /// <summary>Path of msedge.exe / chrome.exe for the HUD window and the VCF browser; empty = auto-detect.</summary>
        public string BrowserPath { get; set; } = "";
        public bool AlwaysOnTop { get; set; } = true;
        public int Width { get; set; } = 460;
        public int Height { get; set; } = 760;
        /// <summary>Loopback port of the HUD; 0 = any free port.</summary>
        public int Port { get; set; }
        /// <summary>Ask before every action, not only the ones the gate flags (supervised / training mode).</summary>
        public bool ConfirmEveryAction { get; set; }
        /// <summary>false (default): the agent has its own pointer (purple cursor) and the user's mouse stays where
        /// they left it; true: real cursor events as before. See <see cref="PointerMode"/>.</summary>
        public bool SystemCursor { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public PointerMode PointerMode => PointerRules.Parse(SystemCursor);
    }

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static ConsoleConfig Parse(string json)
    {
        var c = JsonSerializer.Deserialize<ConsoleConfig>(json, JsonOptions) ?? new ConsoleConfig();
        // Dictionaries deserialise case-sensitive; launchers are matched by name ignoring case.
        c.Apps.Launchers = new Dictionary<string, Launcher>(c.Apps.Launchers, StringComparer.OrdinalIgnoreCase);
        return c;
    }

    public static ConsoleConfig Load(string path)
    {
        var c = Parse(File.ReadAllText(path));
        c.SourcePath = Path.GetFullPath(path);
        return c;
    }

    /// <summary>The managed path first, then the copy next to the executable.</summary>
    public static IEnumerable<string> CandidatePaths(string baseDir)
    {
        var pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrEmpty(pd)) yield return Path.Combine(pd, ProductDir, "console.json");
        yield return Path.Combine(baseDir, "config", "console.json");
    }

    public static ConsoleConfig LoadDefault(string baseDir, string? explicitPath = null)
    {
        if (!string.IsNullOrEmpty(explicitPath)) return Load(explicitPath);
        foreach (var p in CandidatePaths(baseDir))
            if (File.Exists(p)) return Load(p);
        throw new FileNotFoundException("console.json not found (looked in " + string.Join(", ", CandidatePaths(baseDir)) + ")");
    }

    /// <summary>Expands %VARS% and makes a relative path relative to the install directory.</summary>
    public static string ResolvePath(string path, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var p = Environment.ExpandEnvironmentVariables(path.Trim());
        if (!OperatingSystem.IsWindows()) p = p.Replace('\\', '/');
        return Path.IsPathRooted(p) ? p : Path.GetFullPath(Path.Combine(baseDir, p));
    }

    public HostAllowlist BrowserAllowlist() => new(Network.AllowedHosts);

    /// <summary>Static checks; DNS is in <see cref="CheckLlmEndpointAsync"/>. Errors stop the console.</summary>
    public (List<string> Errors, List<string> Warnings) Validate(string baseDir)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        if (!Uri.TryCreate(Llm.BaseUrl, UriKind.Absolute, out var llm) || llm.Scheme is not ("http" or "https"))
            errors.Add($"llm.baseUrl is not an http(s) URL: {Llm.BaseUrl}");
        else
        {
            bool loopback = llm.IsLoopback;
            if (llm.Scheme == "http" && !loopback)
            {
                if (Llm.AllowInsecureHttp) warnings.Add($"LLM 키와 화면 내용이 평문 HTTP로 {llm.Host}에 전송됩니다 (llm.allowInsecureHttp=true)");
                else errors.Add($"llm.baseUrl {Llm.BaseUrl} is plain HTTP to another host: use https (llm.caFile for an internal CA) or set llm.allowInsecureHttp on an isolated segment");
            }
            if (Network.RequirePrivateLlm && IPAddress.TryParse(llm.Host.Trim('[', ']'), out var ip) && !PrivateAddress.IsPrivate(ip)
                && !new HostAllowlist(Network.LlmHosts).IsAllowed(llm.Host))
                errors.Add($"llm.baseUrl points at a public address {llm.Host} (network.requirePrivateLlm)");
        }
        if (Llm.Api is not ("openai" or "anthropic")) errors.Add($"llm.api must be openai or anthropic, got {Llm.Api}");
        // Speech is as sensitive as the screen: the same internal-only rule applies (freefall's "voice stays on this Mac").
        if (!string.IsNullOrWhiteSpace(Stt.BaseUrl))
        {
            if (!Uri.TryCreate(Stt.BaseUrl, UriKind.Absolute, out var sttUri) || sttUri.Scheme is not ("http" or "https"))
                errors.Add($"stt.baseUrl is not an http(s) URL: {Stt.BaseUrl}");
            else if (Network.RequirePrivateLlm && IPAddress.TryParse(sttUri.Host.Trim('[', ']'), out var sip) && !PrivateAddress.IsPrivate(sip)
                     && !new HostAllowlist(Network.LlmHosts).IsAllowed(sttUri.Host))
                errors.Add($"stt.baseUrl points at a public address {sttUri.Host} (network.requirePrivateLlm: voice stays inside)");
        }
        if (Llm.ReasoningEffort is not ("" or "none" or "low" or "high" or "xhigh")) errors.Add($"llm.reasoningEffort must be none, low, high or empty");
        var allow = BrowserAllowlist();
        if (allow.Invalid.Count > 0) errors.Add("network.allowedHosts has invalid entries: " + string.Join(", ", allow.Invalid));
        if (allow.IsEmpty) errors.Add("network.allowedHosts is empty: the agent could not act on any page");
        if (allow.Patterns.Any(p => p is "0.0.0.0/0" or "::/0" or "*" or "*."))
            errors.Add("network.allowedHosts must not allow every host");
        foreach (var (key, file) in new[] { ("profile.promptFile", Profile.PromptFile), ("profile.riskyWordsFile", Profile.RiskyWordsFile), ("llm.caFile", Llm.CaFile) })
        {
            if (string.IsNullOrWhiteSpace(file)) continue;
            var full = ResolvePath(file, baseDir);
            if (!File.Exists(full)) errors.Add($"{key}: file not found: {full}");
        }
        var blocked = AppPolicy.AlwaysBlocked.Concat(Apps.ExtraBlockedProcesses).Select(AppPolicy.NormaliseProcess).ToHashSet();
        foreach (var p in Apps.AllowedProcesses.Select(AppPolicy.NormaliseProcess).Where(blocked.Contains))
            errors.Add($"apps.allowedProcesses contains {p}, which is always blocked");
        foreach (var (name, l) in Apps.Launchers)
        {
            if (string.IsNullOrWhiteSpace(l.Path)) errors.Add($"apps.launchers[{name}].path is empty");
            else if (blocked.Contains(AppPolicy.NormaliseProcess(Path.GetFileName(l.Path.Replace('\\', '/')))))
                errors.Add($"apps.launchers[{name}] starts a blocked program");
        }
        if (new ChangeWindows(Operations.ChangeWindows).Invalid is { Count: > 0 } badWin)
            errors.Add("operations.changeWindows has invalid entries (use e.g. \"Mon-Fri 22:00-06:00\"): " + string.Join(", ", badWin));
        if (new Redactor(Audit.RedactPatterns).Invalid is { Count: > 0 } badRx) errors.Add("audit.redactPatterns has invalid regexes: " + string.Join(", ", badRx));
        if (!string.IsNullOrEmpty(Audit.Syslog) && !SyslogForwarder.TryParse(Audit.Syslog, out _, out _, out _))
            errors.Add("audit.syslog must be udp://host:port or tcp://host:port");
        if (Operations.ApproverAuth is not ("windows" or "id")) errors.Add("operations.approverAuth must be windows or id");
        try { _ = new System.Text.RegularExpressions.Regex(Operations.ChangeTicket.Pattern); }
        catch (ArgumentException) { errors.Add("operations.changeTicket.pattern is not a valid regular expression"); }
        if (Operations.RequirePlan && Operations.ReadOnlyDefault == false && Operations.ChangeWindows.Count == 0)
            warnings.Add("operations.requirePlan이 켜져 있지만 operations.changeWindows가 비어 있어 계획을 언제든 승인할 수 있습니다");
        if (Recording.Scope is not ("window" or "screen")) errors.Add("recording.scope must be window or screen");
        if (Recording.Quality is < 20 or > 95) warnings.Add("recording.quality outside 20..95");
        if (Runbooks.GroupBy(r => r.Name).Any(g => g.Count() > 1)) warnings.Add("runbooks have duplicate names");
        if (Ui.MaxElements is < 40 or > 1000) warnings.Add("ui.maxElements outside 40..1000; using the nearest bound");
        if (!string.IsNullOrEmpty(Stt.BaseUrl) && (!Uri.TryCreate(Stt.BaseUrl, UriKind.Absolute, out var stt) || stt.Scheme != "https" && !stt.IsLoopback && !Llm.AllowInsecureHttp))
            errors.Add("stt.baseUrl must be https (or loopback, or llm.allowInsecureHttp)");
        return (errors, warnings);
    }

    /// <summary>With network.requirePrivateLlm, every address the LLM host resolves to must be internal
    /// (or the host listed in network.llmHosts). Returns an error message or null.</summary>
    public async Task<string?> CheckLlmEndpointAsync(Func<string, Task<IPAddress[]>>? resolve = null)
    {
        if (await CheckPrivateEndpointAsync(Llm.BaseUrl, "LLM", resolve).ConfigureAwait(false) is { } llmProblem) return llmProblem;
        return string.IsNullOrWhiteSpace(Stt.BaseUrl) ? null : await CheckPrivateEndpointAsync(Stt.BaseUrl, "음성 인식(STT)", resolve).ConfigureAwait(false);
    }

    private async Task<string?> CheckPrivateEndpointAsync(string baseUrl, string what, Func<string, Task<IPAddress[]>>? resolve)
    {
        if (!Network.RequirePrivateLlm) return null;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u)) return $"{what} 주소가 올바르지 않습니다";
        var host = u.Host.Trim('[', ']');
        if (new HostAllowlist(Network.LlmHosts).IsAllowed(host)) return null;
        if (IPAddress.TryParse(host, out var ip)) return PrivateAddress.IsPrivate(ip) ? null : $"{what} 주소 {host}는 내부망 주소가 아닙니다";
        IPAddress[] addrs;
        try { addrs = await (resolve ?? Dns.GetHostAddressesAsync)(host).ConfigureAwait(false); }
        catch (Exception ex) { return $"{what} 호스트 {host}의 DNS 조회 실패: {ex.Message}"; }
        if (addrs.Length == 0) return $"{what} 호스트 {host}의 주소가 없습니다";
        var pub = addrs.Where(a => !PrivateAddress.IsPrivate(a)).ToList();
        return pub.Count == 0 ? null : $"{what} 호스트 {host}가 외부 주소({string.Join(", ", pub)})로 조회됩니다 — 내부망 전용 콘솔은 사내 서비스만 사용합니다";
    }

    /// <summary>The core's environment (docs/PROTOCOL.md config table). The key is the only secret.</summary>
    public Dictionary<string, string> AgentEnvironment(string? apiKey, string baseDir)
    {
        var env = new Dictionary<string, string>
        {
            ["SKYDIVE_PLATFORM"] = "windows",
            ["SKYDIVE_LLM_BASE_URL"] = Llm.BaseUrl.Trim(),
            ["SKYDIVE_LLM_MODEL"] = Llm.Model,
            ["SKYDIVE_LLM_API"] = Llm.Api,
            ["SKYDIVE_REASONING_EFFORT"] = Llm.ReasoningEffort,
            ["SKYDIVE_MAX_STEPS"] = Math.Clamp(Llm.MaxSteps, 1, 200).ToString(),
            ["SKYDIVE_MAX_TOKENS"] = Math.Clamp(Llm.MaxTokens, 64, 65536).ToString(),
            ["SKYDIVE_CONTEXT_CHARS"] = Math.Max(4000, Llm.ContextChars).ToString(),
            ["SKYDIVE_SETTLE_MAX_MS"] = Math.Clamp(Llm.SettleMaxMs, 0, 30_000).ToString(),
        };
        if (Llm.NoProxy) env["SKYDIVE_NO_PROXY"] = "1";
        if (Llm.AllowInsecureHttp) env["SKYDIVE_ALLOW_INSECURE_HTTP"] = "1";
        if (Llm.SendScreenshot) env["SKYDIVE_SEND_SCREENSHOT"] = "1";
        if (!string.IsNullOrWhiteSpace(Llm.CaFile)) env["SKYDIVE_CA_FILE"] = ResolvePath(Llm.CaFile, baseDir);
        if (!string.IsNullOrWhiteSpace(Profile.PromptFile)) env["SKYDIVE_PROMPT_EXTRA_FILE"] = ResolvePath(Profile.PromptFile, baseDir);
        if (!string.IsNullOrWhiteSpace(Profile.RiskyWordsFile)) env["SKYDIVE_RISKY_WORDS_FILE"] = ResolvePath(Profile.RiskyWordsFile, baseDir);
        if (!string.IsNullOrEmpty(apiKey)) env["SKYDIVE_LLM_API_KEY"] = apiKey;
        return env;
    }
}

public sealed class ConsoleEndpoint
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary>vcenter | sddc | nsx | avi | ops | automation | other (HUD icon and grouping).</summary>
    public string Kind { get; set; } = "other";
}

public sealed class Runbook
{
    public string Name { get; set; } = "";
    public string Category { get; set; } = "";
    public string Text { get; set; } = "";
    /// <summary>Read-only runbooks change nothing; the HUD marks the others.</summary>
    public bool ReadOnly { get; set; } = true;
    /// <summary>A set: these commands go into the queue one after another (Text is only the description).</summary>
    public List<string> Steps { get; set; } = new();
}

/// <summary>Which programs the agent may see and drive.</summary>
public sealed class AppPolicy
{
    /// <summary>Never observed or driven, whatever the config says: shells, remote shells and consoles, admin
    /// tools, credential stores, IDEs, UAC and sign-in surfaces.</summary>
    public static readonly string[] AlwaysBlocked =
    {
        "cmd", "powershell", "pwsh", "powershell_ise", "windowsterminal", "wt", "openconsole", "conhost", "wsl", "bash",
        "ssh", "putty", "kitty", "mobaxterm", "securecrt", "xshell", "winscp", "mstsc", "vmrc", "vmware", "vmplayer",
        "regedit", "taskmgr", "mmc", "control", "systemsettings", "gpedit", "secpol", "eventvwr", "services",
        "keepass", "keepassxc", "1password", "bitwarden", "credentialuibroker", "consent", "logonui", "lockapp",
        "devenv", "code", "cursor", "notepad++", "rundll32", "msiexec", "explorer",
    };

    private readonly HashSet<string> _allowed;
    private readonly HashSet<string> _blocked;
    private readonly HashSet<string> _browsers;

    public AppPolicy(ConsoleConfig.AppsSection apps)
    {
        _blocked = AlwaysBlocked.Concat(apps.ExtraBlockedProcesses).Select(NormaliseProcess).ToHashSet();
        _allowed = apps.AllowedProcesses.Select(NormaliseProcess).Where(p => !_blocked.Contains(p)).ToHashSet();
        _browsers = apps.BrowserProcesses.Select(NormaliseProcess).ToHashSet();
    }

    public static string NormaliseProcess(string name)
    {
        var n = (name ?? "").Trim().ToLowerInvariant();
        return n.EndsWith(".exe") ? n[..^4] : n;
    }

    public bool IsBrowser(string process) => _browsers.Contains(NormaliseProcess(process));

    /// <summary>Null when the agent may work in this program, otherwise why not.</summary>
    public string? Refusal(string process)
    {
        var p = NormaliseProcess(process);
        if (_blocked.Contains(p)) return $"{p} is blocked for the agent (shell, admin tool or credential store)";
        if (!_allowed.Contains(p)) return $"{p} is not on the console's program allowlist";
        return null;
    }
}
