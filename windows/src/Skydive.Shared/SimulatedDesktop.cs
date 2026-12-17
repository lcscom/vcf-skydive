namespace Skydive;

/// <summary>
/// The simulated desktop of docs/PROTOCOL.md (mirrors the Rust <c>--sim</c> desktop and the macOS host's
/// SimulatedDesktop): <c>Notes</c> (frontmost at start) and <c>Browser</c>, a fake file browser of the repo.
/// Used by the tests and by <c>--sim</c> demo runs of the console on any OS. Accepts both cmd and ctrl shortcuts.
/// </summary>
public sealed class SimulatedDesktop : IDesktop
{
    public enum Status { Unsaved, Saved, Deleted }

    private readonly object _lock = new();

    public string Text { get; private set; } = "";
    public Status NoteStatus { get; private set; } = Status.Unsaved;
    public string? Focused { get; private set; }
    public string FrontApp { get; private set; } = "Notes";
    public string CurrentPath { get; private set; } = "/";
    public List<string> BackStack { get; } = new();
    public int Gen { get; private set; }

    public static readonly Dictionary<string, string[]> Tree = new()
    {
        ["/"] = new[] { "README.md", "core", "mac", "docs", "scripts" },
        ["/core"] = new[] { "Cargo.toml", "crates", "README.md" },
        ["/mac"] = new[] { "Package.swift", "README.md", "Sources" },
        ["/docs"] = new[] { "ARCHITECTURE.md", "PROTOCOL.md", "RESEARCH.md" },
        ["/scripts"] = new[] { "e2e.sh", "run-local-llm.sh", "build-app.sh" },
        ["/core/crates"] = Array.Empty<string>(),
        ["/mac/Sources"] = Array.Empty<string>(),
    };

    public Task<Observation> ObserveAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(new Observation(FrontApp, Elements()));
    }

    public Task<ulong> WaitForSettleAsync(ulong maxMs, CancellationToken ct = default) => Task.FromResult(0UL);

    /// <summary>Show a sign-in form instead of the app (a console session that expired).</summary>
    public bool LoginScreen { get; set; }
    /// <summary>Expire the session after this many performed actions (tests); 0 = never.</summary>
    public int ExpireAfterActions { get; set; }
    private int _performed;

    public List<Element> Elements() => LoginScreen ? LoginElements() : FrontApp == "Notes" ? NotesElements() : BrowserElements();

    private static List<Element> LoginElements() => new()
    {
        new("e90", "window", "Sign in", Frame: new double[] { 0, 0, 600, 400 }),
        new("e91", "textfield", "User name", "administrator@vsphere.local", new double[] { 20, 60, 300, 28 }),
        new("e92", "passwordfield", "Password", Frame: new double[] { 20, 100, 300, 28 }),
        new("e93", "button", "Log in", Frame: new double[] { 20, 140, 100, 32 }),
    };

    private List<Element> NotesElements() => new()
    {
        new("e1", "window", "Untitled note", Frame: new double[] { 0, 0, 600, 400 }),
        new("e2", "textfield", "Note body", Text, new double[] { 20, 40, 560, 280 }),
        new("e3", "button", "Save", Frame: new double[] { 20, 340, 100, 32 }),
        new("e4", "button", "Delete note", Frame: new double[] { 140, 340, 120, 32 }),
        new("e5", "statictext", "status", NoteStatus.ToString().ToLowerInvariant(), new double[] { 300, 346, 200, 20 }),
    };

    private List<Element> BrowserElements()
    {
        string Id(int i) => "e" + (20 * Gen + i);
        var els = new List<Element>
        {
            new(Id(1), "window", "open-skydive — " + CurrentPath, Frame: new double[] { 0, 0, 800, 600 }),
            new(Id(2), "button", "Back", Frame: new double[] { 10, 10, 60, 28 }),
            new(Id(3), "statictext", "path", CurrentPath, new double[] { 80, 14, 700, 20 }),
        };
        if (Tree.TryGetValue(CurrentPath, out var entries))
            for (int k = 0; k < entries.Length; k++)
                els.Add(new(Id(4 + k), "link", entries[k], Frame: new double[] { 20, 50 + 24 * k, 400, 20 }));
        else
            els.Add(new(Id(4), "statictext", "content", "# " + CurrentPath.Split('/').Last(), new double[] { 20, 50, 760, 500 }));
        return els;
    }

    public Task<ActionOutcome> PerformAsync(AgentAction a, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (a.Kind == "open_app") return Task.FromResult(OpenApp(a.Name ?? ""));
            if (a.Kind is "wait" or "done" or "ask") return Task.FromResult(ActionOutcome.Success);
            if (LoginScreen) return Task.FromResult(ActionOutcome.Failure("the sign-in form is on screen"));
            if (ExpireAfterActions > 0 && ++_performed >= ExpireAfterActions) { ExpireAfterActions = 0; _performed = 0; LoginScreen = true; return Task.FromResult(ActionOutcome.Success); }
            return Task.FromResult(FrontApp == "Notes" ? PerformNotes(a) : PerformBrowser(a));
        }
    }

    private ActionOutcome OpenApp(string name)
    {
        switch (name.ToLowerInvariant())
        {
            case "notes" or "메모": FrontApp = "Notes"; break;
            case "browser": FrontApp = "Browser"; break;
            default: return ActionOutcome.Failure("app not available in simulator: " + name);
        }
        return ActionOutcome.Success;
    }

    private static string Norm(string? k) => (k ?? "").ToLowerInvariant().Replace(" ", "");

    private ActionOutcome PerformNotes(AgentAction a)
    {
        switch (a.Kind)
        {
            case "click": return ClickNotes(a.Target ?? "");
            case "type":
                if (Focused != "e2") return ActionOutcome.Failure("no focused text field (click e2 first)");
                Text += a.Text;
                NoteStatus = Status.Unsaved;
                return ActionOutcome.Success;
            case "key":
                if (Norm(a.Keys) is "cmd+s" or "command+s" or "meta+s" or "super+s" or "ctrl+s" or "control+s") return ClickNotes("e3");
                return ActionOutcome.Failure("unsupported key combo in simulator: " + a.Keys);
            case "scroll":
                if (a.Target != null && !new[] { "e1", "e2", "e3", "e4", "e5" }.Contains(a.Target)) return ActionOutcome.Failure("unknown target " + a.Target);
                return ActionOutcome.Success;
            default:
                return ActionOutcome.Failure("unknown action " + a.Kind);
        }
    }

    private ActionOutcome ClickNotes(string target)
    {
        switch (target)
        {
            case "e2": Focused = "e2"; break;
            case "e3": NoteStatus = Status.Saved; break;
            case "e4": Text = ""; NoteStatus = Status.Deleted; break;
            case "e1" or "e5": break;
            default: return ActionOutcome.Failure("unknown target " + target);
        }
        return ActionOutcome.Success;
    }

    private ActionOutcome PerformBrowser(AgentAction a)
    {
        switch (a.Kind)
        {
            case "click":
                var el = BrowserElements().FirstOrDefault(e => e.Id == a.Target);
                if (el == null) return ActionOutcome.Failure("unknown target " + a.Target);
                if (el.Role == "link")
                {
                    BackStack.Add(CurrentPath);
                    CurrentPath = CurrentPath == "/" ? "/" + el.Label : CurrentPath + "/" + el.Label;
                    Gen++;
                    return ActionOutcome.Success;
                }
                return el.Role == "button" && el.Label == "Back" ? Back() : ActionOutcome.Success;
            case "type":
                return ActionOutcome.Failure("no text field in Browser");
            case "key":
                if (Norm(a.Keys) is "cmd+[" or "command+[" or "meta+[" or "super+[" or "alt+left") return Back();
                return ActionOutcome.Failure("unsupported key combo in simulator: " + a.Keys);
            case "scroll":
                return ActionOutcome.Success;
            default:
                return ActionOutcome.Failure("unknown action " + a.Kind);
        }
    }

    private ActionOutcome Back()
    {
        if (BackStack.Count == 0) return ActionOutcome.Failure("no history");
        CurrentPath = BackStack[^1];
        BackStack.RemoveAt(BackStack.Count - 1);
        Gen++;
        return ActionOutcome.Success;
    }
}
