using System.Globalization;
using System.Text.RegularExpressions;

namespace Skydive.Policy;

/// <summary>
/// Change windows: when changes may be approved. Entries like <c>Mon-Fri 22:00-06:00</c>, <c>Sat 00:00-24:00</c>,
/// <c>Daily 18:00-23:00</c> (local time). A span that ends before it starts runs past midnight and belongs to the
/// day it starts on. No entries = always open.
/// </summary>
public sealed class ChangeWindows
{
    private sealed record Span(bool[] Days, int StartMin, int EndMin, string Text);
    private readonly List<Span> _spans = new();
    public IReadOnlyList<string> Invalid { get; }
    public bool AlwaysOpen => _spans.Count == 0;

    private static readonly string[] DayNames = { "sun", "mon", "tue", "wed", "thu", "fri", "sat" };

    public ChangeWindows(IEnumerable<string> entries)
    {
        var invalid = new List<string>();
        foreach (var raw in entries)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (TryParse(raw.Trim(), out var span)) _spans.Add(span!);
            else invalid.Add(raw);
        }
        Invalid = invalid;
    }

    private static bool TryParse(string s, out Span? span)
    {
        span = null;
        var m = Regex.Match(s, @"^(?<days>[A-Za-z,\-]+)\s+(?<h1>\d{1,2}):(?<m1>\d{2})\s*-\s*(?<h2>\d{1,2}):(?<m2>\d{2})$");
        if (!m.Success) return false;
        var days = new bool[7];
        foreach (var part in m.Groups["days"].Value.ToLowerInvariant().Split(','))
        {
            if (part is "daily" or "everyday" or "all") { Array.Fill(days, true); continue; }
            var range = part.Split('-');
            int a = Array.IndexOf(DayNames, range[0].Length >= 3 ? range[0][..3] : range[0]);
            int b = range.Length == 2 ? Array.IndexOf(DayNames, range[1].Length >= 3 ? range[1][..3] : range[1]) : a;
            if (a < 0 || b < 0 || range.Length > 2) return false;
            for (int d = a; ; d = (d + 1) % 7) { days[d] = true; if (d == b) break; }
        }
        int start = int.Parse(m.Groups["h1"].Value) * 60 + int.Parse(m.Groups["m1"].Value);
        int end = int.Parse(m.Groups["h2"].Value) * 60 + int.Parse(m.Groups["m2"].Value);
        if (start > 24 * 60 || end > 24 * 60 || start == end) return false;
        span = new Span(days, start, end, s);
        return true;
    }

    public bool IsOpen(DateTime local)
    {
        if (AlwaysOpen) return true;
        int min = local.Hour * 60 + local.Minute;
        int today = (int)local.DayOfWeek, yesterday = (today + 6) % 7;
        foreach (var s in _spans)
        {
            if (s.StartMin < s.EndMin)
            {
                if (s.Days[today] && min >= s.StartMin && min < s.EndMin) return true;
            }
            else
            {
                if (s.Days[today] && min >= s.StartMin) return true;      // evening part
                if (s.Days[yesterday] && min < s.EndMin) return true;     // after midnight
            }
        }
        return false;
    }

    public string Describe() => AlwaysOpen ? "항상" : string.Join(", ", _spans.Select(s => s.Text));
}

/// <summary>Masks personal and secret data in everything the console writes (audit, syslog, HUD, reports).</summary>
public sealed class Redactor
{
    public static readonly string[] DefaultPatterns =
    {
        @"\b\d{6}-?[1-4]\d{6}\b",                                   // 주민등록번호 / 외국인등록번호
        @"\b(?:\d{4}[- ]?){3}\d{4}\b",                              // 카드번호
        @"(?i)\b(password|passwd|pwd|secret|token|api[_-]?key|비밀번호|암호)\s*[:=]\s*\S+", // key=value secrets
        @"\b(?:sk|pk|ghp|xox[bp])-[A-Za-z0-9_\-]{16,}\b",           // API-key shaped tokens
    };

    private readonly List<Regex> _rx;
    public IReadOnlyList<string> Invalid { get; }

    public Redactor(IEnumerable<string> patterns)
    {
        _rx = new List<Regex>();
        var bad = new List<string>();
        foreach (var p in patterns)
        {
            try { _rx.Add(new Regex(p, RegexOptions.Compiled | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100))); }
            catch (ArgumentException) { bad.Add(p); }
        }
        Invalid = bad;
    }

    public string Apply(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        foreach (var r in _rx)
        {
            try
            {
                s = r.Replace(s, m => m.Groups.Count > 1 && m.Groups[1].Success
                    ? m.Value[..(m.Groups[1].Index - m.Index + m.Groups[1].Length)] + "=***"
                    : "[마스킹됨]");
            }
            catch (RegexMatchTimeoutException) { }
        }
        return s;
    }
}

public static class OpsPolicy
{
    /// <summary>Labels of fields that only search or filter (allowed to type into in read-only mode).</summary>
    private static readonly Regex SearchLabel = new(@"(?i)search|filter|find|query|검색|필터|찾기|주소", RegexOptions.CultureInvariant);

    public static bool IsSearchField(Element? e) =>
        e != null && e.Role is "textfield" or "combobox" or "searchfield" && SearchLabel.IsMatch(e.Label);

    /// <summary>The first configured high-risk word in the text (word boundaries for ASCII, substring for Hangul).</summary>
    public static string? MatchWord(string text, IEnumerable<string> words)
    {
        var lower = text.ToLowerInvariant();
        foreach (var w in words.Select(w => w.Trim().ToLowerInvariant()).Where(w => w.Length > 0))
        {
            if (!w.All(c => c < 128)) { if (lower.Contains(w)) return w; continue; }
            int i = 0;
            while ((i = lower.IndexOf(w, i, StringComparison.Ordinal)) >= 0)
            {
                bool before = i > 0 && char.IsLetterOrDigit(lower[i - 1]);
                bool after = i + w.Length < lower.Length && char.IsLetterOrDigit(lower[i + w.Length]);
                if (!before && !after) return w;
                i += w.Length;
            }
        }
        return null;
    }

    /// <summary>Fills <c>{{name}}</c> / <c>{{name:default}}</c> in a runbook; unknown names keep their default.</summary>
    public static string FillTemplate(string text, IReadOnlyDictionary<string, string> values) =>
        Regex.Replace(text, @"\{\{\s*([^}:]+?)\s*(?::([^}]*))?\}\}", m =>
        {
            var name = m.Groups[1].Value.Trim();
            return values.TryGetValue(name, out var v) && v.Length > 0 ? v : m.Groups[2].Value;
        });

    /// <summary>The parameters of a runbook text, in order: (name, default).</summary>
    public static List<(string Name, string Default)> TemplateParams(string text) =>
        Regex.Matches(text, @"\{\{\s*([^}:]+?)\s*(?::([^}]*))?\}\}").Select(m => (m.Groups[1].Value.Trim(), m.Groups[2].Value))
            .GroupBy(p => p.Item1).Select(g => g.First()).ToList();
}

/// <summary>Per-user command history and favourites (%LOCALAPPDATA%\SkydiveVCF\history.json).</summary>
public sealed class CommandHistory
{
    public sealed record Item(string Text, DateTimeOffset LastUsed, int Count, bool Favorite);

    private readonly string _path;
    private readonly object _lock = new();
    private List<Item> _items = new();
    public const int Max = 200;

    public CommandHistory(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
                _items = System.Text.Json.JsonSerializer.Deserialize<List<Item>>(File.ReadAllText(path)) ?? new();
        }
        catch (Exception) { _items = new(); }
    }

    public IReadOnlyList<Item> Items
    {
        get { lock (_lock) return _items.OrderByDescending(i => i.Favorite).ThenByDescending(i => i.LastUsed).ToList(); }
    }

    public void Add(string text, DateTimeOffset? at = null)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        lock (_lock)
        {
            var old = _items.FirstOrDefault(i => i.Text == text);
            _items.Remove(old!);
            _items.Add(new Item(text, at ?? DateTimeOffset.Now, (old?.Count ?? 0) + 1, old?.Favorite ?? false));
            // keep every favourite; drop the oldest plain entries past the cap
            var plain = _items.Where(i => !i.Favorite).OrderByDescending(i => i.LastUsed).Skip(Max).ToHashSet();
            _items.RemoveAll(plain.Contains);
            Save();
        }
    }

    public bool SetFavorite(string text, bool fav)
    {
        lock (_lock)
        {
            var i = _items.FindIndex(x => x.Text == text);
            if (i < 0)
            {
                if (!fav) return false;
                _items.Add(new Item(text, DateTimeOffset.Now, 0, true));
            }
            else _items[i] = _items[i] with { Favorite = fav };
            Save();
            return true;
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, System.Text.Json.JsonSerializer.Serialize(_items));
        }
        catch (Exception) { }
    }
}
