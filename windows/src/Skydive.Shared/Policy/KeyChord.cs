namespace Skydive.Policy;

/// <summary>
/// A key combination such as <c>ctrl+shift+z</c>, normalised like the core's safety gate (aliases folded,
/// modifiers in the order ctrl, alt, shift, cmd, win). On Windows <c>cmd</c> means ctrl, since models trained
/// on macOS transcripts often say cmd+c.
/// </summary>
public sealed record KeyChord(IReadOnlyList<string> Modifiers, string Key)
{
    private static readonly string[] Order = { "ctrl", "alt", "shift", "cmd", "win" };

    public static KeyChord? Parse(string? keys)
    {
        var lower = (keys ?? "").ToLowerInvariant().Replace(" ", "");
        if (lower.Length == 0) return null;
        bool plusKey = lower.EndsWith("++");
        var body = plusKey ? lower[..^2] : lower;
        var mods = new List<string>();
        string? key = plusKey ? "+" : null;
        foreach (var part in body.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var m = part switch
            {
                "ctrl" or "control" or "ctl" => "ctrl",
                "alt" or "option" or "opt" or "menu" => "alt",
                "shift" => "shift",
                "cmd" or "command" or "meta" or "super" => "cmd",
                "win" or "windows" or "lwin" or "rwin" => "win",
                _ => null,
            };
            if (m != null) { if (!mods.Contains(m)) mods.Add(m); continue; }
            if (key != null) return null; // two non-modifier keys
            key = part switch
            {
                "escape" => "esc",
                "del" => "delete",
                "pgup" => "pageup",
                "pgdn" => "pagedown",
                "arrowup" => "up",
                "arrowdown" => "down",
                "arrowleft" => "left",
                "arrowright" => "right",
                "return" => "enter",
                _ => part,
            };
        }
        if (key == null && mods.Count == 1)
        {
            key = mods[0]; // a lone modifier is a key press of its own ("win", "shift")
            mods.Clear();
        }
        if (key == null) return null;
        return new KeyChord(Order.Where(mods.Contains).ToList(), key);
    }

    public string Normalised => string.Join("+", Modifiers.Append(Key));

    /// <summary>Windows virtual-key codes: modifiers first (pressed in order, released in reverse), then the
    /// key. Null when the key has no virtual key (an unknown name).</summary>
    public IReadOnlyList<ushort>? ToVirtualKeys()
    {
        if (VirtualKey(Key) is not ushort vk) return null;
        var list = new List<ushort>();
        foreach (var m in Modifiers)
        {
            ushort mv = m switch { "ctrl" or "cmd" => 0x11, "alt" => 0x12, "shift" => 0x10, _ => 0x5B };
            if (!list.Contains(mv)) list.Add(mv);
        }
        list.Add(vk);
        return list;
    }

    public static ushort? VirtualKey(string key)
    {
        if (key.Length == 1)
        {
            char c = key[0];
            if (c is >= 'a' and <= 'z') return (ushort)(0x41 + (c - 'a'));
            if (c is >= '0' and <= '9') return (ushort)(0x30 + (c - '0'));
            return c switch
            {
                '[' => 0xDB, ']' => 0xDD, '=' or '+' => 0xBB, '-' => 0xBD, ',' => 0xBC, '.' => 0xBE,
                '/' => 0xBF, ';' => 0xBA, '\'' => 0xDE, '`' => 0xC0, '\\' => 0xDC,
                _ => null,
            };
        }
        if (key.Length is 2 or 3 && key[0] == 'f' && int.TryParse(key[1..], out var fn) && fn is >= 1 and <= 24)
            return (ushort)(0x70 + fn - 1);
        return key switch
        {
            "enter" => 0x0D, "tab" => 0x09, "esc" => 0x1B, "space" => 0x20, "backspace" => 0x08,
            "delete" or "forwarddelete" => 0x2E, "insert" => 0x2D, "home" => 0x24, "end" => 0x23,
            "pageup" => 0x21, "pagedown" => 0x22, "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28,
            "ctrl" or "cmd" => 0x11, "alt" => 0x12, "shift" => 0x10, "win" => 0x5B,
            "plus" => 0xBB, "minus" => 0xBD, "browserback" => 0xA6, "browserforward" => 0xA7,
            "browserrefresh" => 0xA8, "apps" or "contextmenu" => 0x5D, "printscreen" => 0x2C,
            _ => null,
        };
    }

    /// <summary>Combos the console never sends, approved or not: Windows-key shortcuts (Run, Explorer, settings),
    /// Ctrl+Alt+..., the task manager and window switching (they lead outside the console's policy).</summary>
    public string? BlockedOnConsole()
    {
        var n = Normalised;
        if (Modifiers.Contains("win") || Key is "win" or "lwin" or "rwin" or "windows") return "Windows-key shortcuts are disabled on this console";
        if (Modifiers.Contains("ctrl") && Modifiers.Contains("alt")) return "Ctrl+Alt shortcuts are disabled on this console";
        if (n is "ctrl+shift+esc" or "alt+tab" or "alt+shift+tab" or "alt+esc" or "alt+space" or "ctrl+esc" or "alt+f4" or "printscreen")
            return $"{n} is disabled on this console";
        return null;
    }

    /// <summary>Keys that only move the browser away from a page (address bar focus, back/forward, Escape):
    /// the only keys allowed while the current page is outside the host allowlist.</summary>
    public bool IsBrowserNavigation() => Normalised is "ctrl+l" or "alt+d" or "f6" or "alt+left" or "alt+right" or "alt+home" or "esc" or "browserback" or "browserforward";

    /// <summary>Keys that need KEYEVENTF_EXTENDEDKEY when sent by virtual key (arrows, navigation block, Win).</summary>
    public static bool IsExtended(ushort vk) => vk is (>= 0x21 and <= 0x28) or 0x2D or 0x2E or 0x5B or 0x5C or 0x5D or (>= 0xA6 and <= 0xAC);
}
