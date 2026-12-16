using System.Diagnostics;
using System.Text;
using System.Threading.Channels;

namespace Skydive;

/// <summary>Something the UI can be observed through and driven: the Windows desktop or the simulator.
/// <c>wait</c>, <c>done</c> and <c>ask</c> are handled by the session and never reach <see cref="PerformAsync"/>.</summary>
public interface IDesktop
{
    Task<Observation> ObserveAsync(CancellationToken ct = default);
    Task<ActionOutcome> PerformAsync(AgentAction action, CancellationToken ct = default);
    /// <summary>Waits until the screen stops changing, at most <paramref name="maxMs"/>; returns how long it waited.</summary>
    Task<ulong> WaitForSettleAsync(ulong maxMs, CancellationToken ct = default);
}

/// <summary>Anything that speaks the protocol from the host side: the real child process or a test fake.</summary>
public interface IAgentTransport
{
    /// <summary>Events from the core, in order; completes when the core's stdout closes.</summary>
    ChannelReader<AgentEvent> Events { get; }
    void Send(string line);
}

/// <summary>Spawns <c>skydive-agent</c> and talks NDJSON over its stdio. Settings and the API key reach
/// the child through its environment only (never argv, never a message); the child inherits only an
/// allowlist of the console's own environment.</summary>
public sealed class AgentBridge : IAgentTransport, IDisposable
{
    private readonly Process _process = new();
    private readonly Channel<AgentEvent> _events = Channel.CreateUnbounded<AgentEvent>(new UnboundedChannelOptions { SingleReader = true });
    private readonly object _writeLock = new();
    private readonly Action<string> _onStderr;
    private readonly Action<string> _onBadLine;
    private StreamWriter? _stdin;

    public string ExecutablePath { get; }
    public ChannelReader<AgentEvent> Events => _events.Reader;

    /// <summary>Variables of this process that the child may inherit. Nothing like
    /// <c>SKYDIVE_*</c> from the parent: the console's settings come from its managed config only.</summary>
    public static readonly string[] InheritedVariables =
    {
        "SystemRoot", "SYSTEMROOT", "windir", "SystemDrive", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA",
        "APPDATA", "ProgramData", "COMPUTERNAME", "USERNAME", "USERDOMAIN", "NUMBER_OF_PROCESSORS",
        "PROCESSOR_ARCHITECTURE", "HOME", "USER", "LANG", "LC_ALL", "TMPDIR", "RUST_LOG", "RUST_BACKTRACE",
    };

    public AgentBridge(string executablePath, IReadOnlyDictionary<string, string> environment,
                       Action<string>? onStderr = null, Action<string>? onBadLine = null)
    {
        ExecutablePath = executablePath;
        _onStderr = onStderr ?? (_ => { });
        _onBadLine = onBadLine ?? (_ => { });
        var psi = new ProcessStartInfo(executablePath)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            StandardInputEncoding = new UTF8Encoding(false),
            WorkingDirectory = Path.GetDirectoryName(executablePath) ?? Environment.CurrentDirectory,
        };
        // Case-insensitive on Windows semantics; on Linux both https_proxy and HTTPS_PROXY may exist (first wins).
        var parent = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in psi.Environment) parent.TryAdd(kv.Key, kv.Value);
        psi.Environment.Clear();
        foreach (var k in InheritedVariables)
            if (parent.TryGetValue(k, out var v) && v != null && !psi.Environment.ContainsKey(k)) psi.Environment[k] = v;
        // A minimal PATH: the agent is a self-contained binary and needs system DLLs only.
        psi.Environment["PATH"] = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32")
            : "/usr/bin:/bin";
        foreach (var (k, v) in environment) psi.Environment[k] = v;
        _process.StartInfo = psi;
    }

    public void Start()
    {
        if (!File.Exists(ExecutablePath)) throw new FileNotFoundException("skydive-agent not found", ExecutablePath);
        _process.Start();
        _stdin = _process.StandardInput;
        _stdin.AutoFlush = true;
        _stdin.NewLine = "\n";
        var stdout = _process.StandardOutput;
        var stderr = _process.StandardError;
        new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = stdout.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try { _events.Writer.TryWrite(AgentEvent.Parse(line)); }
                    catch (Exception) { _onBadLine(line); }
                }
            }
            catch (IOException) { }
            finally { _events.Writer.TryComplete(); }
        }) { IsBackground = true, Name = "skydive-agent.stdout" }.Start();
        new Thread(() =>
        {
            try
            {
                string? line;
                while ((line = stderr.ReadLine()) != null) _onStderr(line);
            }
            catch (IOException) { }
        }) { IsBackground = true, Name = "skydive-agent.stderr" }.Start();
    }

    public bool IsRunning
    {
        get { try { return !_process.HasExited; } catch (InvalidOperationException) { return false; } }
    }

    public int ProcessId => _process.Id;

    public void Send(string line)
    {
        if (_stdin == null || !IsRunning) throw new InvalidOperationException("skydive-agent is not running");
        lock (_writeLock) _stdin.WriteLine(line);
    }

    /// <summary>Sends <c>shutdown</c>, waits for a clean exit, then kills the process.</summary>
    public void Shutdown(TimeSpan? timeout = null)
    {
        try { Send(HostMessage.Shutdown()); } catch (Exception) { }
        try { _stdin?.Close(); } catch (Exception) { }
        try
        {
            if (!_process.WaitForExit((int)(timeout ?? TimeSpan.FromSeconds(2)).TotalMilliseconds)) _process.Kill(true);
        }
        catch (InvalidOperationException) { }
    }

    public void Dispose()
    {
        if (IsRunning) Shutdown();
        _process.Dispose();
    }
}
