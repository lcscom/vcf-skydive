using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Skydive.Policy;
using Skydive.Windows.Interop;
using static Skydive.Windows.Interop.Native;

namespace Skydive.Windows;

/// <summary>
/// The Windows desktop as the agent sees and drives it: UI Automation for observation (one cached subtree read
/// per observation), real mouse clicks for web content (a UIA Invoke is not a user gesture), UIA patterns
/// elsewhere, SendInput for typing and keys. Every observation and every action passes the console's policy:
/// only allowlisted programs, only allowlisted hosts in a browser, never a password field, never a shell.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UiaDesktop : IDesktop, IDisposable
{
    private sealed class Entry
    {
        public required IUIAutomationElement El;
        public required string Role;
        public required string Label;
        public double[]? Frame;
        public bool InWeb;
        public bool Password;
    }

    private static readonly HashSet<string> ActionableRoles = new()
    {
        "button", "link", "textfield", "passwordfield", "checkbox", "radiobutton", "combobox", "menuitem", "tab",
        "listitem", "row", "treeitem", "slider", "spinner", "columnheader", "window", "document",
    };

    private static readonly HashSet<string> TextBearingRoles = new()
    {
        "link", "button", "menuitem", "tab", "listitem", "treeitem", "row", "checkbox", "radiobutton", "columnheader",
    };

    private static readonly int[] CachedProperties =
    {
        UiaIds.RuntimeId, UiaIds.ControlType, UiaIds.Name, UiaIds.ClassName, UiaIds.BoundingRectangle, UiaIds.IsEnabled,
        UiaIds.IsOffscreen, UiaIds.IsPassword, UiaIds.ValueValue, UiaIds.IsValuePatternAvailable, UiaIds.FrameworkId,
        UiaIds.ToggleState, UiaIds.IsTogglePatternAvailable, UiaIds.ExpandCollapseState, UiaIds.IsExpandCollapsePatternAvailable,
        UiaIds.SelectionItemIsSelected, UiaIds.IsSelectionItemPatternAvailable, UiaIds.HasKeyboardFocus,
    };

    private readonly ConsoleConfig _cfg;
    private readonly AppPolicy _apps;
    private readonly HostAllowlist _hosts;
    private readonly InputInjector _input;
    private readonly Win32Loop _loop;
    private readonly ScreenWatcher? _watcher;
    private readonly Func<IntPtr, bool> _isOwnWindow;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly int _maxElements;
    private readonly uint _ownPid = (uint)Environment.ProcessId;

    private IUIAutomation? _uia;
    private IUIAutomationCacheRequest? _cache;
    private IUIAutomationTreeWalker? _walker;

    // Stable ids (LIVE.md §2.4): runtime id -> "eN" for as long as the window lives.
    private IntPtr _idHwnd;
    private readonly Dictionary<string, string> _idByRuntime = new();
    private int _nextId = 1;
    private Dictionary<string, Entry> _entries = new();
    /// <summary>The last element the agent clicked was a password field. Chromium does not always report
    /// IsPassword on the focused element, so typing is refused on this signal too.</summary>
    private bool _passwordArmed;

    private IntPtr _observedHwnd;
    private uint _observedPid;
    private bool _observedBrowser;
    private IUIAutomationElement? _document;
    private IUIAutomationElement? _omnibox;
    private IntPtr _preferredTarget;
    private readonly Dictionary<uint, string> _appNames = new();

    /// <summary>The window the agent last observed (screenshots are taken of it), else the current target.</summary>
    public IntPtr TargetWindow => _observedHwnd != IntPtr.Zero && IsWindow(_observedHwnd) ? _observedHwnd : ResolveTarget();

    /// <summary>Last address seen in the target browser (HUD status, audit).</summary>
    public string? LastUrl { get; private set; }
    public string? LastApp { get; private set; }
    public string? LastRefusal { get; private set; }
    /// <summary>Label and role of an id in the latest observation (audit trail, HUD log).</summary>
    public (string Role, string Label)? Describe(string id) => _entries.TryGetValue(id, out var e) ? (e.Role, e.Label) : null;

    public UiaDesktop(ConsoleConfig cfg, InputInjector input, Win32Loop loop, ScreenWatcher? watcher, Func<IntPtr, bool> isOwnWindow)
    {
        _cfg = cfg;
        _apps = new AppPolicy(cfg.Apps);
        _hosts = cfg.BrowserAllowlist();
        _input = input;
        _loop = loop;
        _watcher = watcher;
        _isOwnWindow = isOwnWindow;
        _maxElements = Math.Clamp(cfg.Ui.MaxElements, 40, 1000);
        Pointer = cfg.Ui.PointerMode;
    }

    /// <summary>Agent pointer (default): the user's cursor is put back after each real click or scroll.</summary>
    public PointerMode Pointer { get; }
    /// <summary>Where the agent clicked or scrolled, for the on-screen agent cursor.</summary>
    public Action<PointerEvent>? OnPointer { get; set; }

    private const string ButtonHeldError = "the user is holding a mouse button (dragging or selecting); wait, then observe again";

    private void RealClick(POINT p)
    {
        OnPointer?.Invoke(new PointerEvent(PointerKind.Click, p.X, p.Y));
        if (Pointer == PointerMode.Agent) _input.ClickRestoringCursor(p.X, p.Y);
        else _input.Click(p.X, p.Y);
    }

    private void ShowAt(double[]? rect, PointerKind kind)
    {
        if (rect != null && rect[2] >= 1 && rect[3] >= 1)
            OnPointer?.Invoke(new PointerEvent(kind, (int)Math.Round(rect[0] + rect[2] / 2), (int)Math.Round(rect[1] + rect[3] / 2)));
    }

    // ------------------------------------------------------------------ target window

    /// <summary>The window the agent works in: the foreground window unless that is the console itself, in
    /// which case the window the user was in before.</summary>
    public IntPtr ResolveTarget()
    {
        if (_preferredTarget != IntPtr.Zero && IsWindow(_preferredTarget) && GetForegroundWindow() == _preferredTarget) return _preferredTarget;
        _preferredTarget = IntPtr.Zero;
        var fg = GetForegroundWindow();
        if (fg != IntPtr.Zero && !IsOurs(fg)) return fg;
        var last = _loop.LastForeignForeground;
        return last != IntPtr.Zero && IsWindow(last) && IsWindowVisible(last) && !IsOurs(last) ? last : IntPtr.Zero;
    }

    private bool IsOurs(IntPtr hwnd) => _isOwnWindow(hwnd) || ProcessIdOf(hwnd) == _ownPid;

    private static string ProcessName(uint pid)
    {
        try { using var p = Process.GetProcessById((int)pid); return p.ProcessName; }
        catch (Exception) { return "unknown"; }
    }

    private string FriendlyName(uint pid, string process)
    {
        if (_appNames.TryGetValue(pid, out var n)) return n;
        try
        {
            using var p = Process.GetProcessById((int)pid);
            var desc = p.MainModule?.FileVersionInfo.FileDescription;
            n = string.IsNullOrWhiteSpace(desc) ? process : desc.Trim();
        }
        catch (Exception) { n = process; }
        if (_appNames.Count > 200) _appNames.Clear();
        return _appNames[pid] = n;
    }

    // ------------------------------------------------------------------ UIA plumbing (MTA pool threads only)

    private IUIAutomation Uia()
    {
        if (_uia != null) return _uia;
        _uia = (IUIAutomation)new CUIAutomation();
        var cr = _uia.CreateCacheRequest();
        foreach (var p in CachedProperties) cr.AddProperty(p);
        cr.put_TreeScope(UiaIds.TreeScope_Subtree);
        cr.put_TreeFilter(_uia.get_ControlViewCondition());
        cr.put_AutomationElementMode(UiaIds.AutomationElementMode_Full);
        _cache = cr;
        _walker = _uia.get_ControlViewWalker();
        return _uia;
    }

    private static async Task<T> WithTimeout<T>(Func<T> work, int ms, T onTimeout)
    {
        var t = Task.Run(work);
        return await Task.WhenAny(t, Task.Delay(ms)).ConfigureAwait(false) == t ? await t.ConfigureAwait(false) : onTimeout;
    }

    // ------------------------------------------------------------------ observe

    public async Task<Observation> ObserveAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var obs = await WithTimeout(ObserveNow, 12_000,
                new Observation(LastApp ?? "(unknown)", new List<Element>(), "Reading the UI tree timed out (the page may still be loading); observe again or ask the user.")).ConfigureAwait(false);
            if (_watcher is { IsRunning: true })
            {
                var regions = _watcher.TakeDirty();
                obs.Regions = regions;
                if (_cfg.Llm.SendScreenshot && regions.Count > 0)
                {
                    obs.Crops = regions.OrderByDescending(r => r[2] * r[3]).Take(3)
                        .Select(r => ScreenWatcher.CropJpegBase64(r) is { } b64 ? new Crop(r, b64) : null)
                        .Where(c => c != null).Select(c => c!).ToList();
                }
            }
            return obs;
        }
        finally
        {
            _gate.Release();
        }
    }

    private Observation Refused(string app, string note)
    {
        _entries = new Dictionary<string, Entry>();
        _document = _omnibox = null;
        LastRefusal = note;
        return new Observation(app, new List<Element>(), note);
    }

    private Observation ObserveNow()
    {
        var hwnd = ResolveTarget();
        if (hwnd == IntPtr.Zero)
            return Refused("(none)", "No target window. Ask the user to bring the VCF console browser to the front, or open it with open_app.");
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        var pid = ProcessIdOf(hwnd);
        var proc = ProcessName(pid);
        var app = FriendlyName(pid, proc);
        LastApp = app;
        _observedHwnd = hwnd;
        _observedPid = pid;
        _observedBrowser = _apps.IsBrowser(proc);
        if (_apps.Refusal(proc) is { } why)
            return Refused(app, $"Blocked: {why}. Nothing here may be read or changed. Switch to an allowed program with open_app, or ask the user.");

        var uia = Uia();
        if (hwnd != _idHwnd)
        {
            _idHwnd = hwnd;
            _idByRuntime.Clear();
            _nextId = 1;
        }

        IUIAutomationElement root;
        root = null!;
        for (int attempt = 0; ; attempt++)
        {
            // Chromium rebuilds its accessibility tree while a page renders: a failed read usually works a moment later.
            try { root = uia.ElementFromHandleBuildCache(hwnd, _cache!); break; }
            catch (COMException ex) when (attempt < 2 && IsTransient(ex)) { Thread.Sleep(150 * (attempt + 1)); }
            catch (COMException ex) { return Refused(app, $"The window's UI tree could not be read ({ex.HResult:X8}); observe again."); }
        }

        GetWindowRect(hwnd, out var wr);
        var visible = new double[] { wr.Left, wr.Top, wr.Width, wr.Height };

        var found = new List<(Element E, Entry X)>();
        var inWeb = new List<bool>();
        int visited = 0, offscreen = 0;
        IUIAutomationElement? document = null, omnibox = null;
        string? docUrl = null, omniUrl = null;
        var stack = new Stack<(IUIAutomationElement El, int Depth, bool InWeb, string? LabeledParent)>();
        stack.Push((root, 0, false, null));
        while (stack.Count > 0 && found.Count < _maxElements * 3 && visited < 6000)
        {
            var (el, depth, web, labeledParent) = stack.Pop();
            visited++;
            int ct = UiaValues.Int(UiaValues.Cached(el, UiaIds.ControlType));
            if (ct is UiaIds.ScrollBar or UiaIds.Thumb or UiaIds.TitleBar or UiaIds.Separator or UiaIds.ToolTip) continue;
            var cls = UiaValues.Str(UiaValues.Cached(el, UiaIds.ClassName));
            var rect = UiaValues.Rect(UiaValues.Cached(el, UiaIds.BoundingRectangle));
            var frame = rect == null ? null : new[] { Math.Round(rect[0]), Math.Round(rect[1]), Math.Round(rect[2]), Math.Round(rect[3]) };
            bool isPassword = UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsPassword));
            var role = RoleOf(ct, isPassword);
            bool isDocument = ct == UiaIds.Document;
            bool webHere = web || (_observedBrowser && isDocument);
            if (depth > 0 && (UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsOffscreen)) || !ElementBudget.IsOnScreen(frame, visible)))
            {
                offscreen++;
                continue; // scrolled out of view: neither it nor its children can be clicked now
            }
            var label = UiaValues.Str(UiaValues.Cached(el, UiaIds.Name)).Trim();
            string? value = null;
            if (!isPassword && UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsValuePatternAvailable)))
            {
                var v = UiaValues.Str(UiaValues.Cached(el, UiaIds.ValueValue));
                if (v.Length > 0) value = ElementBudget.Truncate(v.Replace("\r", " ").Replace("\n", " "), 200);
            }
            if (_observedBrowser && isDocument && document == null && value != null) { document = el; docUrl = value; }
            if (_observedBrowser && omnibox == null && cls == "OmniboxViewViews") { omnibox = el; omniUrl = value; }
            var state = StateOf(el, role);
            if (state != null) value = value == null ? state : value + " · " + state;
            if (role == "row" && (label.Length == 0 || label.Length > 160))
                label = RowLabel(el); // data grids (Clarity): "web-seg-01 | T1-GW-01 | Success"
            else if (label.Length == 0 && TextBearingRoles.Contains(role)) label = ElementBudget.DerivedLabel(DescendantTexts(el, 3));
            label = ElementBudget.Truncate(label.Replace("\r", " ").Replace("\n", " "), 160);
            bool repeatsParent = role == "statictext" && labeledParent != null && (label.Length == 0 || labeledParent.Contains(label));
            if (role.Length > 0 && !repeatsParent && IsInteresting(role, label, value))
            {
                var e = new Element("", role, label, value, frame,
                    UiaValues.BoolOpt(UiaValues.Cached(el, UiaIds.IsEnabled)) == false ? false : null);
                found.Add((e, new Entry { El = el, Role = role, Label = label, Frame = frame, InWeb = webHere, Password = isPassword }));
                inWeb.Add(webHere);
            }
            if (depth >= 40) continue;
            IUIAutomationElementArray? kids = null;
            try { kids = el.GetCachedChildren(); } catch (COMException) { }
            if (kids == null) continue;
            int n = kids.get_Length();
            var lp = TextBearingRoles.Contains(role) && label.Length > 0 ? label : labeledParent;
            for (int i = n - 1; i >= 0; i--) stack.Push((kids.GetElement(i), depth + 1, webHere, lp));
        }

        _document = document;
        _omnibox = omnibox;
        string? note = null;
        bool hidePage = false;
        if (_observedBrowser)
        {
            var url = UrlInfo.Parse(docUrl) ?? UrlInfo.Parse(omniUrl);
            LastUrl = url?.Display;
            var (verdict, reason) = BrowserPolicy.Evaluate(url, _hosts, _cfg.Network.BlockUnknownBrowserHosts);
            if (verdict == UrlVerdict.Blocked)
            {
                hidePage = true;
                note = $"Blocked page: {reason}. Its content is hidden and actions in it are refused. Use the address bar to open an allowed VCF/ANS console, or ask the user.";
                LastRefusal = note;
            }
            else LastRefusal = null;
        }
        else LastRefusal = null;

        var keep = ElementBudget.Select(inWeb, _maxElements);
        var elements = new List<Element>();
        var entries = new Dictionary<string, Entry>();
        foreach (var i in keep)
        {
            var (e, x) = found[i];
            if (hidePage && x.InWeb) continue;
            string key;
            try { key = UiaValues.RuntimeKey(UiaValues.Ints(UiaValues.Cached(x.El, UiaIds.RuntimeId))); }
            catch (COMException) { key = ""; }
            if (key.Length == 0) key = "anon:" + i;
            if (!_idByRuntime.TryGetValue(key, out var id))
            {
                id = "e" + _nextId++;
                _idByRuntime[key] = id;
            }
            if (entries.ContainsKey(id)) continue;
            entries[id] = x;
            elements.Add(e with { Id = id });
        }
        if (_idByRuntime.Count > 5000)
        {
            var live = entries.Keys.ToHashSet();
            foreach (var k in _idByRuntime.Where(kv => !live.Contains(kv.Value)).Select(kv => kv.Key).ToList()) _idByRuntime.Remove(k);
        }
        _entries = entries;

        var notes = new List<string>();
        if (note != null) notes.Add(note);
        if (found.Count > keep.Count) notes.Add($"showing {keep.Count} of {found.Count}+ elements (page content first)");
        if (offscreen > 0) notes.Add("elements scrolled out of view are hidden; scroll to reach them");
        if (_observedBrowser && document == null && !hidePage)
            notes.Add("the page content is not readable yet (still loading?): wait briefly and observe again");
        if (found.Any(f => f.X.Password && !(hidePage && f.X.InWeb))) notes.Add("a password field is on screen: the user signs in themselves; never type into it");
        return new Observation(app, elements, notes.Count > 0 ? string.Join("; ", notes) : null);
    }

    private static string RoleOf(int ct, bool password) => ct switch
    {
        UiaIds.Button or UiaIds.SplitButton => "button",
        UiaIds.Hyperlink => "link",
        UiaIds.Edit => password ? "passwordfield" : "textfield",
        UiaIds.CheckBox => "checkbox",
        UiaIds.RadioButton => "radiobutton",
        UiaIds.ComboBox => "combobox",
        UiaIds.MenuItem => "menuitem",
        UiaIds.Menu => "menu",
        UiaIds.MenuBar => "menubar",
        UiaIds.TabItem => "tab",
        UiaIds.Tab => "tablist",
        UiaIds.ListItem => "listitem",
        UiaIds.List => "list",
        UiaIds.DataItem => "row",
        UiaIds.DataGrid or UiaIds.Table => "table",
        UiaIds.TreeItem => "treeitem",
        UiaIds.Tree => "tree",
        UiaIds.Text => "statictext",
        UiaIds.Window => "window",
        UiaIds.Document => "document",
        UiaIds.Image => "image",
        UiaIds.Slider => "slider",
        UiaIds.Spinner => "spinner",
        UiaIds.HeaderItem => "columnheader",
        UiaIds.Header => "header",
        UiaIds.Group => "group",
        UiaIds.Pane => "pane",
        UiaIds.ToolBar => "toolbar",
        UiaIds.StatusBar => "statusbar",
        UiaIds.ProgressBar => "progressbar",
        UiaIds.Calendar => "calendar",
        UiaIds.Custom => "custom",
        UiaIds.AppBar => "appbar",
        _ => "",
    };

    private static bool IsInteresting(string role, string label, string? value) =>
        ActionableRoles.Contains(role) || label.Length > 0 || (value != null && role == "statictext");

    private static string? StateOf(IUIAutomationElement el, string role)
    {
        var parts = new List<string>();
        if (UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsTogglePatternAvailable)))
            parts.Add(UiaValues.Int(UiaValues.Cached(el, UiaIds.ToggleState)) switch { 1 => "checked", 2 => "mixed", _ => "unchecked" });
        if (UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsSelectionItemPatternAvailable)) && UiaValues.Bool(UiaValues.Cached(el, UiaIds.SelectionItemIsSelected)))
            parts.Add("selected");
        if (UiaValues.Bool(UiaValues.Cached(el, UiaIds.IsExpandCollapsePatternAvailable)) && role is not "document")
        {
            var s = UiaValues.Int(UiaValues.Cached(el, UiaIds.ExpandCollapseState));
            if (s is 0 or 1) parts.Add(s == 1 ? "expanded" : "collapsed");
        }
        if (UiaValues.Bool(UiaValues.Cached(el, UiaIds.HasKeyboardFocus))) parts.Add("focused");
        return parts.Count > 0 ? string.Join(" ", parts) : null;
    }

    /// <summary>A grid row's cells joined with " | ", at most 200 chars: what an operator reads in the row.</summary>
    private static string RowLabel(IUIAutomationElement row)
    {
        var cells = new List<string>();
        foreach (var t in DescendantTexts(row, 5))
        {
            var c = t.Trim();
            if (c.Length > 0 && (cells.Count == 0 || cells[^1] != c)) cells.Add(c);
            if (cells.Count >= 12) break;
        }
        return ElementBudget.Truncate(string.Join(" | ", cells), 200);
    }

    /// <summary>COM errors that mean "the element or tree changed under us", worth one more try.</summary>
    public static bool IsTransient(COMException ex) => unchecked((uint)ex.HResult) is 0x80040201 /* UIA_E_ELEMENTNOTAVAILABLE */
        or 0x80131505 /* UIA_E_TIMEOUT */ or 0x80010108 /* RPC_E_DISCONNECTED */ or 0x800401FD /* CO_E_OBJNOTCONNECTED */
        or 0x80070005 /* E_ACCESSDENIED during navigation */;

    /// <summary>The element behind an id went away (re-rendered by the page): read the window again and take the
    /// one element with the same role and label (nearest to the old position). The old id then points to it.</summary>
    private Entry? Reacquire(string id, Entry old)
    {
        var before = old.Frame;
        ObserveNow();
        var candidates = _entries.Values.Where(e => e.Role == old.Role && e.Label == old.Label && old.Label.Length > 0).ToList();
        if (candidates.Count == 0) return null;
        var best = candidates.OrderBy(e => before == null || e.Frame == null ? 0
            : Math.Abs(e.Frame[0] - before[0]) + Math.Abs(e.Frame[1] - before[1])).First();
        if (candidates.Count > 1 && before == null) return null; // ambiguous: let the agent look again
        _entries[id] = best;
        return best;
    }

    private static IEnumerable<string> DescendantTexts(IUIAutomationElement el, int depth)
    {
        if (depth <= 0) yield break;
        IUIAutomationElementArray? kids = null;
        try { kids = el.GetCachedChildren(); } catch (COMException) { }
        if (kids == null) yield break;
        int n = kids.get_Length();
        for (int i = 0; i < n && i < 20; i++)
        {
            var k = kids.GetElement(i);
            if (UiaValues.Int(UiaValues.Cached(k, UiaIds.ControlType)) == UiaIds.Text) yield return UiaValues.Str(UiaValues.Cached(k, UiaIds.Name));
            foreach (var t in DescendantTexts(k, depth - 1)) yield return t;
        }
    }

    // ------------------------------------------------------------------ settle

    public async Task<ulong> WaitForSettleAsync(ulong maxMs, CancellationToken ct = default)
    {
        if (_watcher is { IsRunning: true }) return await _watcher.WaitForSettleAsync(maxMs, ct).ConfigureAwait(false);
        var wait = Math.Min(maxMs, 600UL);
        await Task.Delay((int)wait, ct).ConfigureAwait(false);
        return wait;
    }

    // ------------------------------------------------------------------ act

    public async Task<ActionOutcome> PerformAsync(AgentAction a, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (a.Kind == "open_app") return await OpenAppAsync(a.Name ?? "", ct).ConfigureAwait(false);
            if (Guard() is { } refusal) return ActionOutcome.Failure(refusal);
            var r = a.Kind switch
            {
                "click" => await Task.Run(() => Click(a.Target ?? ""), ct).ConfigureAwait(false),
                "type" => await TypeAsync(a.Text ?? "", ct).ConfigureAwait(false),
                "key" => await Task.Run(() => Key(a.Keys ?? ""), ct).ConfigureAwait(false),
                "scroll" => await Task.Run(() => Scroll(a.Target, a.Dy, a.Dx ?? 0), ct).ConfigureAwait(false),
                _ => ActionOutcome.Failure("unsupported action " + a.Kind),
            };
            _loop.NoteInjected();
            return r;
        }
        catch (InvalidOperationException ex) { return ActionOutcome.Failure(ex.Message); }
        catch (COMException ex) { return ActionOutcome.Failure($"UI Automation error {ex.HResult:X8}: the element may be gone; observe again"); }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-checks the policy at action time: the window may have changed or navigated since it was observed.
    /// A page outside the allowlist is not a refusal of everything: the browser's own controls (address bar,
    /// Back) stay usable so the agent can leave it, and <see cref="_pageBlocked"/> limits the actions to those.</summary>
    private string? Guard()
    {
        _pageBlocked = false;
        if (_observedHwnd == IntPtr.Zero || !IsWindow(_observedHwnd)) return "the observed window is gone; observe again";
        if (LastRefusal != null && _entries.Count == 0) return "refused: " + LastRefusal;
        var proc = ProcessName(_observedPid);
        if (_apps.Refusal(proc) is { } why) return "refused: " + why;
        if (_observedBrowser)
        {
            string? url = null;
            try
            {
                if (_document != null) url = UiaValues.Str(_document.GetCurrentPropertyValue(UiaIds.ValueValue));
                else if (_omnibox != null) url = UiaValues.Str(_omnibox.GetCurrentPropertyValue(UiaIds.ValueValue));
            }
            catch (COMException) { url = null; }
            var info = UrlInfo.Parse(url);
            // A document that went away (navigation) reads empty: the observation that follows re-checks it.
            if (info != null)
                _pageBlocked = BrowserPolicy.Evaluate(info, _hosts, _cfg.Network.BlockUnknownBrowserHosts).Verdict == UrlVerdict.Blocked;
            else if (LastRefusal != null)
                _pageBlocked = true;
        }
        return null;
    }

    private bool _pageBlocked;
    private const string BlockedPageError = "refused: the current page is outside the console's host allowlist; only the browser's address bar and Back are usable";

    private bool Activate(IntPtr hwnd)
    {
        if (GetForegroundWindow() == hwnd) return true;
        if (IsIconic(hwnd)) ShowWindow(hwnd, SW_RESTORE);
        IsGUIThread(true);
        var fg = GetForegroundWindow();
        uint fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        uint me = GetCurrentThreadId();
        bool attached = fgThread != 0 && fgThread != me && AttachThreadInput(me, fgThread, true);
        try
        {
            BringWindowToTop(hwnd);
            SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) AttachThreadInput(me, fgThread, false);
        }
        for (int i = 0; i < 10 && GetForegroundWindow() != hwnd; i++) Thread.Sleep(20);
        return GetForegroundWindow() == hwnd;
    }

    private ActionOutcome Click(string id)
    {
        if (!_entries.TryGetValue(id, out var x)) return ActionOutcome.Failure($"{id} is not on the current screen");
        try { return ClickEntry(id, x); }
        catch (COMException ex) when (IsTransient(ex))
        {
            var again = Reacquire(id, x);
            return again == null
                ? ActionOutcome.Failure($"{id} disappeared (the page re-rendered); observe again")
                : ClickEntry(id, again);
        }
    }

    private ActionOutcome ClickEntry(string id, Entry x)
    {
        if (_pageBlocked && x.InWeb) return ActionOutcome.Failure(BlockedPageError);
        _passwordArmed = x.Password;
        var el = x.El;
        var rect = UiaValues.Rect(UiaValues.Current(el, UiaIds.BoundingRectangle));
        if (UiaValues.Bool(UiaValues.Current(el, UiaIds.IsOffscreen)) || rect == null || rect[2] < 1 || rect[3] < 1)
        {
            TryPattern<IUIAutomationScrollItemPattern>(el, UiaIds.ScrollItem, p => p.ScrollIntoView());
            Thread.Sleep(120);
            rect = UiaValues.Rect(UiaValues.Current(el, UiaIds.BoundingRectangle));
        }
        if (IsIconic(_observedHwnd)) ShowWindow(_observedHwnd, SW_RESTORE);
        if (x.Role == "treeitem" && rect is { Length: 4 }) rect = OwnRow(el, rect);
        bool preferMouse = x.InWeb || x.Role is "textfield" or "passwordfield" or "combobox" or "document";
        string? coveredBy = null;
        var hitPoint = preferMouse ? VerifiedPoint(el, rect, out coveredBy) : null;
        if (hitPoint == null && preferMouse && _popupOnTop)
        {
            // A browser popup of the target (form suggestions, autofill) lies over the spot. Escape closes such
            // popups first (Chromium keeps the key from the page while one is open); then look again. Found on a
            // real desktop: a filter's earlier value came back as a suggestion list covering the grid's first row.
            if (Activate(_observedHwnd))
            {
                _input.TapKey(0x1B);
                Thread.Sleep(150);
                hitPoint = VerifiedPoint(el, rect, out coveredBy);
                if (hitPoint == null && coveredBy != null) coveredBy += " (a browser popup; Escape did not close it)";
            }
        }
        if (hitPoint is { } p)
        {
            if (InputInjector.UserButtonDown) return ActionOutcome.Failure(ButtonHeldError);
            RealClick(p);
            return ActionOutcome.Success;
        }
        // Web content whose centre is covered (a modal dialog, a banner) is not clicked through accessibility
        // either: an operator could not click it, so the agent must deal with what is on top first.
        // Options of an open list (a native <select> popup, an ARIA listbox) are on top by definition; where the
        // hit test cannot prove it, the list's own selection pattern picks the option like a click would.
        if (x.InWeb && x.Role == "listitem" && TryPattern<IUIAutomationSelectionItemPattern>(el, UiaIds.SelectionItem, sp => sp.Select()))
        {
            ShowAt(rect, PointerKind.Click);
            return ActionOutcome.Success;
        }
        if (x.InWeb && rect != null && rect[2] >= 1 && rect[3] >= 1)
            return ActionOutcome.Failure($"{id} is covered by {coveredBy ?? "another element or window"} (a dialog may be open); observe and handle what is on top");
        if (TryPatterns(el))
        {
            ShowAt(rect, PointerKind.Click); // no cursor moved: only the agent cursor shows where
            return ActionOutcome.Success;
        }
        if (VerifiedPoint(el, rect, out _) is { } q)
        {
            if (InputInjector.UserButtonDown) return ActionOutcome.Failure(ButtonHeldError);
            RealClick(q);
            return ActionOutcome.Success;
        }
        try
        {
            el.SetFocus();
            return new ActionOutcome(true, null);
        }
        catch (COMException)
        {
            return ActionOutcome.Failure($"{id} could not be clicked (covered by another window or not clickable)");
        }
    }

    /// <summary>The centre of the element, if a real click there lands on the element itself (or something
    /// inside it): no other window on top, and the UIA hit test agrees. A coordinate click must never hit
    /// something the model did not choose.</summary>
    /// <summary>The window under a point belongs to the target: its own top-level window, or a popup it owns in
    /// the same process (a native &lt;select&gt; list, a context menu, a date picker are separate windows).</summary>
    private bool OnTargetSurface(IntPtr under)
    {
        if (under == IntPtr.Zero) return false;
        var root = GetAncestor(under, GA_ROOT);
        var target = GetAncestor(_observedHwnd, GA_ROOT);
        if (root == target) return true;
        if (ProcessIdOf(root) != ProcessIdOf(target)) return false;
        for (var o = GetWindow(root, GW_OWNER); o != IntPtr.Zero; o = GetWindow(o, GW_OWNER))
            if (GetAncestor(o, GA_ROOT) == target) return true;
        return false;
    }

    /// <summary>An expanded tree node's box holds its children too (vSphere's inventory tree, Clarity trees): its
    /// centre is a child node. The node itself is its own row, the band of its first child (the label) — found on
    /// a real desktop when clicking "Cluster-01" selected an ESXi host under it.</summary>
    private double[] OwnRow(IUIAutomationElement el, double[] rect)
    {
        if (rect[3] <= 40) return rect;
        try
        {
            if (_walker?.GetFirstChildElement(el) is { } first && UiaValues.Rect(UiaValues.Current(first, UiaIds.BoundingRectangle)) is { } c
                && c[3] >= 1 && c[3] < rect[3] * 0.8 && c[1] >= rect[1] - 1 && c[1] + c[3] <= rect[1] + rect[3] + 1)
                return new[] { rect[0], c[1], rect[2], c[3] };
        }
        catch (COMException) { }
        return new[] { rect[0], rect[1], rect[2], Math.Min(rect[3], 24) };
    }

    /// <summary>Hides the console's own overlays (agent cursor, hint ring) at once, when a hit test lands on one.</summary>
    public Action? HideOverlays { get; set; }

    /// <summary>Set by the latest <see cref="VerifiedPoint"/>: the spot is covered by a popup window owned by the target.</summary>
    private bool _popupOnTop;

    private POINT? VerifiedPoint(IUIAutomationElement el, double[]? rect, out string? coveredBy)
    {
        coveredBy = null;
        _popupOnTop = false;
        if (rect == null || rect[2] < 1 || rect[3] < 1) return null;
        var p = new POINT((int)Math.Round(rect[0] + rect[2] / 2), (int)Math.Round(rect[1] + rect[3] / 2));
        var under = WindowFromPoint(p);
        if (under != IntPtr.Zero && ProcessIdOf(under) == _ownPid && !_isOwnWindow(GetAncestor(under, GA_ROOT)) && HideOverlays != null)
        {
            // Our own overlay sits on the spot: take it away and look again (the target, not the arrow, must answer).
            HideOverlays();
            Thread.Sleep(30);
            under = WindowFromPoint(p);
        }
        if (!OnTargetSurface(under))
        {
            coveredBy = $"another window ({ClassNameOf(under)}, pid {ProcessIdOf(under)})";
            return null;
        }
        bool inPopup = GetAncestor(under, GA_ROOT) != GetAncestor(_observedHwnd, GA_ROOT);
        var uia = Uia();
        IUIAutomationElement? node;
        try { node = uia.ElementFromPoint(p); } catch (COMException) { return null; }
        try
        {
            if (node != null && (uint)UiaValues.Int(UiaValues.Current(node, UiaIds.ProcessId)) == _ownPid && HideOverlays != null)
            {
                HideOverlays();
                Thread.Sleep(30);
                node = uia.ElementFromPoint(p);
            }
        }
        catch (COMException) { return null; }
        var hit = node;
        for (int i = 0; i < 15 && node != null; i++)
        {
            try
            {
                if (uia.CompareElements(node, el) != 0) return p;
                node = _walker!.GetParentElement(node);
            }
            catch (COMException) { return null; }
        }
        _popupOnTop = inPopup;
        try
        {
            if (hit != null)
                coveredBy = (inPopup ? "a browser popup with " : "") + $"{RoleOf(UiaValues.Int(UiaValues.Current(hit, UiaIds.ControlType)), false)} \"{ElementBudget.Truncate(UiaValues.Str(UiaValues.Current(hit, UiaIds.Name)), 50)}\"";
        }
        catch (COMException) { }
        return null;
    }

    private static string ClassNameOf(IntPtr hwnd)
    {
        var buf = new char[128];
        int n = GetClassName(hwnd, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : "?";
    }

    private static bool TryPattern<T>(IUIAutomationElement el, int patternId, Action<T> act) where T : class
    {
        try
        {
            if (el.GetCurrentPattern(patternId) is T p)
            {
                act(p);
                return true;
            }
        }
        catch (COMException) { }
        catch (InvalidCastException) { }
        return false;
    }

    private static bool TryPatterns(IUIAutomationElement el) =>
        TryPattern<IUIAutomationInvokePattern>(el, UiaIds.Invoke, p => p.Invoke())
        || TryPattern<IUIAutomationSelectionItemPattern>(el, UiaIds.SelectionItem, p => p.Select())
        || TryPattern<IUIAutomationTogglePattern>(el, UiaIds.Toggle, p => p.Toggle())
        || TryPattern<IUIAutomationExpandCollapsePattern>(el, UiaIds.ExpandCollapse, p =>
        {
            if (p.get_CurrentExpandCollapseState() == 0) p.Expand(); else p.Collapse();
        })
        || TryPattern<IUIAutomationLegacyIAccessiblePattern>(el, UiaIds.LegacyIAccessible, p => p.DoDefaultAction());

    private async Task<ActionOutcome> TypeAsync(string text, CancellationToken ct)
    {
        var check = await Task.Run(() =>
        {
            var uia = Uia();
            IUIAutomationElement focused;
            try { focused = uia.GetFocusedElement(); }
            catch (COMException) { return "no element has keyboard focus: click the text field first"; }
            var fpid = (uint)UiaValues.Int(UiaValues.Current(focused, UiaIds.ProcessId));
            if (fpid != _observedPid) return "keyboard focus is not in the target window: click the text field first";
            bool omnibox = _observedBrowser && UiaValues.Str(UiaValues.Current(focused, UiaIds.ClassName)) == "OmniboxViewViews";
            if (UiaValues.Bool(UiaValues.Current(focused, UiaIds.IsPassword)) || (!omnibox && (_passwordArmed || FocusOnPasswordEntry(focused))))
                return PasswordError;
            if (_pageBlocked && !omnibox) return BlockedPageError;
            if (omnibox)
            {
                var url = UrlInfo.Parse(text.TrimEnd('\n', '\r'));
                var (verdict, reason) = BrowserPolicy.Evaluate(url, _hosts, true);
                if (url == null || verdict == UrlVerdict.Blocked)
                    return "the address bar only takes a full URL of an allowed host" + (url == null ? " (search is disabled on this console)" : $" ({reason})");
            }
            return null;
        }, ct).ConfigureAwait(false);
        if (check != null) return ActionOutcome.Failure(check);
        if (!Activate(_observedHwnd)) return ActionOutcome.Failure("the target window could not be brought to the front; click an element in it first");
        await _input.TypeAsync(text, ct).ConfigureAwait(false);
        return ActionOutcome.Success;
    }

    private const string PasswordError = "this is a password field: the user types passwords themselves; ask them to sign in";

    /// <summary>The focused element sits on an observed password field (same runtime id, or its centre lies
    /// inside one): web engines may expose the focus as an inner node without IsPassword.</summary>
    private bool FocusOnPasswordEntry(IUIAutomationElement focused)
    {
        var pw = _entries.Values.Where(e => e.Password).ToList();
        if (pw.Count == 0) return false;
        try
        {
            var uia = Uia();
            foreach (var e in pw) if (uia.CompareElements(focused, e.El) != 0) return true;
            var r = UiaValues.Rect(UiaValues.Current(focused, UiaIds.BoundingRectangle));
            if (r == null || r[2] < 1 || r[3] < 1) return false;
            double cx = r[0] + r[2] / 2, cy = r[1] + r[3] / 2;
            foreach (var e in pw)
            {
                var f = UiaValues.Rect(UiaValues.Current(e.El, UiaIds.BoundingRectangle)) ?? e.Frame;
                if (f != null && cx >= f[0] && cx <= f[0] + f[2] && cy >= f[1] && cy <= f[1] + f[3]) return true;
            }
        }
        catch (COMException) { return true; } // cannot tell: fail closed while a password field is on screen
        return false;
    }

    private ActionOutcome Key(string keys)
    {
        var chord = KeyChord.Parse(keys);
        if (chord == null) return ActionOutcome.Failure($"cannot read key combo \"{keys}\"");
        if (chord.BlockedOnConsole() is { } why) return ActionOutcome.Failure(why);
        if (_passwordArmed && chord.Normalised is "ctrl+v" or "shift+insert" or "ctrl+shift+v")
            return ActionOutcome.Failure(PasswordError);
        // Keys that move focus away from the field the agent clicked (next field, address bar, close).
        if (chord.Normalised is "tab" or "shift+tab" or "ctrl+l" or "alt+d" or "f6" or "escape" or "esc") _passwordArmed = false;
        if (_pageBlocked && !chord.IsBrowserNavigation() && !(chord.Normalised == "enter" && FocusIsOmnibox()))
            return ActionOutcome.Failure(BlockedPageError);
        var vks = chord.ToVirtualKeys();
        if (vks == null) return ActionOutcome.Failure($"unknown key \"{chord.Key}\"");
        if (!Activate(_observedHwnd)) return ActionOutcome.Failure("the target window could not be brought to the front; click an element in it first");
        _input.Chord(vks);
        return ActionOutcome.Success;
    }

    private bool FocusIsOmnibox()
    {
        try { return UiaValues.Str(UiaValues.Current(Uia().GetFocusedElement(), UiaIds.ClassName)) == "OmniboxViewViews"; }
        catch (COMException) { return false; }
    }

    private ActionOutcome Scroll(string? target, int dy, int dx)
    {
        POINT p;
        if (target != null)
        {
            if (!_entries.TryGetValue(target, out var x)) return ActionOutcome.Failure($"{target} is not on the current screen");
            if (_pageBlocked && x.InWeb) return ActionOutcome.Failure(BlockedPageError);
            var rect = UiaValues.Rect(UiaValues.Current(x.El, UiaIds.BoundingRectangle)) ?? x.Frame;
            if (rect == null) return ActionOutcome.Failure($"{target} has no position");
            GetWindowRect(_observedHwnd, out var wr);
            // Clamp into the window: a list taller than the window is scrolled where it is visible.
            int cx = (int)Math.Clamp(rect[0] + rect[2] / 2, wr.Left + 8, wr.Right - 8);
            int cy = (int)Math.Clamp(rect[1] + Math.Min(rect[3] / 2, 200), wr.Top + 8, wr.Bottom - 8);
            p = new POINT(cx, cy);
        }
        else
        {
            if (_pageBlocked) return ActionOutcome.Failure(BlockedPageError);
            GetWindowRect(_observedHwnd, out var wr);
            p = new POINT(wr.Left + wr.Width / 2, wr.Top + wr.Height / 2);
        }
        if (!OnTargetSurface(WindowFromPoint(p)))
            return ActionOutcome.Failure("another window covers that spot");
        if (InputInjector.UserButtonDown) return ActionOutcome.Failure(ButtonHeldError);
        OnPointer?.Invoke(new PointerEvent(PointerKind.Scroll, p.X, p.Y));
        if (Pointer == PointerMode.Agent) _input.ScrollRestoringCursor(p.X, p.Y, dy, dx);
        else _input.Scroll(p.X, p.Y, dy, dx);
        return ActionOutcome.Success;
    }

    private async Task<ActionOutcome> OpenAppAsync(string name, CancellationToken ct)
    {
        var (key, launcher) = FindLauncher(name);
        if (launcher == null)
            return ActionOutcome.Failure($"\"{name}\" cannot be opened from this console (allowed: {string.Join(", ", _cfg.Apps.Launchers.Keys)})");
        var before = GetForegroundWindow();
        Launch(launcher, null);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 10_000)
        {
            await Task.Delay(150, ct).ConfigureAwait(false);
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != before && !IsOurs(fg) && _apps.Refusal(ProcessName(ProcessIdOf(fg))) == null)
            {
                _preferredTarget = fg;
                return ActionOutcome.Success;
            }
        }
        return ActionOutcome.Success; // started; its window may have opened behind the HUD
    }

    public (string? Key, ConsoleConfig.Launcher? Launcher) FindLauncher(string name)
    {
        var n = name.Trim();
        foreach (var (k, l) in _cfg.Apps.Launchers)
            if (string.Equals(k, n, StringComparison.OrdinalIgnoreCase) || l.Aliases.Any(a => string.Equals(a, n, StringComparison.OrdinalIgnoreCase)))
                return (k, l);
        return (null, null);
    }

    /// <summary>Starts a configured launcher, optionally with one URL (from the HUD's console list).</summary>
    public static void Launch(ConsoleConfig.Launcher l, string? url)
    {
        var psi = new ProcessStartInfo(Environment.ExpandEnvironmentVariables(l.Path)) { UseShellExecute = false };
        foreach (var arg in l.Args) psi.ArgumentList.Add(Environment.ExpandEnvironmentVariables(arg));
        if (!string.IsNullOrEmpty(url)) psi.ArgumentList.Add(url);
        using var _ = Process.Start(psi);
    }

    public void Dispose()
    {
        _gate.Dispose();
        if (_uia != null) Marshal.FinalReleaseComObject(_uia);
    }
}
