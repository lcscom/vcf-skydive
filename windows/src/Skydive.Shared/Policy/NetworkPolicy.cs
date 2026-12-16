using System.Net;
using System.Net.Sockets;

namespace Skydive.Policy;

/// <summary>
/// Which hosts the console may act on, and which LLM endpoints count as internal.
/// Patterns: <c>vc01.vcf.local</c> (exact), <c>*.vcf.local</c> (subdomains only), <c>.vcf.local</c>
/// (the domain and its subdomains), <c>10.20.30.40</c>, <c>10.0.0.0/8</c>, <c>fd00::/8</c>.
/// </summary>
public sealed class HostAllowlist
{
    private readonly List<string> _exact = new();
    private readonly List<string> _suffixes = new();       // ".vcf.local": subdomains
    private readonly List<string> _domains = new();        // "vcf.local": the domain itself too
    private readonly List<(IPAddress Net, int Bits)> _cidrs = new();

    public IReadOnlyList<string> Patterns { get; }
    public IReadOnlyList<string> Invalid { get; }

    public HostAllowlist(IEnumerable<string> patterns)
    {
        var all = new List<string>();
        var invalid = new List<string>();
        foreach (var raw in patterns)
        {
            var p = (raw ?? "").Trim().ToLowerInvariant().TrimEnd('.');
            if (p.Length == 0) continue;
            all.Add(p);
            if (p.Contains('/'))
            {
                if (TryParseCidr(p, out var net, out var bits)) _cidrs.Add((net, bits));
                else invalid.Add(raw!);
            }
            else if (p.StartsWith("*.")) _suffixes.Add(p[1..]);
            else if (p.StartsWith('.')) { _suffixes.Add(p); _domains.Add(p[1..]); }
            else if (p.Contains('*')) invalid.Add(raw!); // only a leading "*." is supported
            else _exact.Add(NormaliseHost(p));
        }
        Patterns = all;
        Invalid = invalid;
    }

    public bool IsEmpty => _exact.Count + _suffixes.Count + _cidrs.Count == 0;

    public bool IsAllowed(string host)
    {
        var h = NormaliseHost(host);
        if (h.Length == 0) return false;
        if (IPAddress.TryParse(h, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return _exact.Contains(ip.ToString()) || _cidrs.Any(c => InCidr(ip, c.Net, c.Bits));
        }
        if (_exact.Contains(h) || _domains.Contains(h)) return true;
        return _suffixes.Any(s => h.EndsWith(s, StringComparison.Ordinal) && h.Length > s.Length);
    }

    public static string NormaliseHost(string host)
    {
        var h = (host ?? "").Trim().ToLowerInvariant().TrimEnd('.');
        if (h.StartsWith('[') && h.EndsWith(']')) h = h[1..^1];
        if (IPAddress.TryParse(h, out var ip))
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            return ip.ToString();
        }
        return h;
    }

    public static bool TryParseCidr(string s, out IPAddress net, out int bits)
    {
        net = IPAddress.None;
        bits = 0;
        var parts = s.Split('/');
        if (parts.Length != 2 || !IPAddress.TryParse(parts[0], out var ip) || !int.TryParse(parts[1], out bits)) return false;
        int max = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (bits < 0 || bits > max) return false;
        net = ip;
        return true;
    }

    public static bool InCidr(IPAddress ip, IPAddress net, int bits)
    {
        if (ip.AddressFamily != net.AddressFamily) return false;
        var a = ip.GetAddressBytes();
        var b = net.GetAddressBytes();
        int full = bits / 8, rest = bits % 8;
        for (int i = 0; i < full; i++) if (a[i] != b[i]) return false;
        if (rest == 0) return true;
        int mask = 0xFF << (8 - rest) & 0xFF;
        return (a[full] & mask) == (b[full] & mask);
    }
}

public static class PrivateAddress
{
    private static readonly (IPAddress Net, int Bits)[] Ranges =
    {
        (IPAddress.Parse("10.0.0.0"), 8), (IPAddress.Parse("172.16.0.0"), 12), (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("127.0.0.0"), 8), (IPAddress.Parse("169.254.0.0"), 16), (IPAddress.Parse("100.64.0.0"), 10),
        (IPAddress.Parse("::1"), 128), (IPAddress.Parse("fc00::"), 7), (IPAddress.Parse("fe80::"), 10),
    };

    /// <summary>RFC 1918, loopback, link-local, CGNAT (often used inside data centres) and IPv6 ULA.</summary>
    public static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return Ranges.Any(r => HostAllowlist.InCidr(ip, r.Net, r.Bits));
    }
}

/// <summary>What the console knows about a browser tab's address.</summary>
public sealed record UrlInfo(string Scheme, string Host, string Display)
{
    /// <summary>Parses an address-bar value. Chromium hides "https://" in the omnibox, so a value without a
    /// scheme is read as https. Returns null when nothing usable is there.</summary>
    public static UrlInfo? Parse(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0 || s.Contains(' ')) return null;
        var lower = s.ToLowerInvariant();
        foreach (var internalScheme in new[] { "about:", "edge:", "chrome:", "brave:", "file:", "data:", "javascript:", "view-source:", "blob:" })
            if (lower.StartsWith(internalScheme))
                return new UrlInfo(internalScheme.TrimEnd(':'), "", s);
        if (!lower.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host)) return null;
        return new UrlInfo(u.Scheme.ToLowerInvariant(), HostAllowlist.NormaliseHost(u.Host), u.GetLeftPart(UriPartial.Path));
    }
}

public enum UrlVerdict { Allowed, InternalPage, Blocked }

public static class BrowserPolicy
{
    /// <summary>Browser pages the agent may use even though they have no host: a blank or new tab, so it can type
    /// an address. Settings, extensions, flags and downloads pages are not on it.</summary>
    public static readonly string[] SafeInternalPages =
    {
        "about:blank", "edge://newtab", "chrome://newtab", "chrome://new-tab-page", "edge://new-tab-page",
    };

    public static (UrlVerdict Verdict, string Reason) Evaluate(UrlInfo? url, HostAllowlist allow, bool blockUnknown)
    {
        if (url == null)
            return blockUnknown ? (UrlVerdict.Blocked, "the page address could not be read") : (UrlVerdict.Allowed, "");
        if (url.Host.Length == 0)
        {
            var d = url.Display.ToLowerInvariant().TrimEnd('/');
            return SafeInternalPages.Any(p => d == p || d.StartsWith(p + "/") || d.StartsWith(p + "?"))
                ? (UrlVerdict.InternalPage, "")
                : (UrlVerdict.Blocked, $"browser page {ElementBudget.Truncate(url.Display, 60)} is not allowed");
        }
        if (url.Scheme is not ("https" or "http"))
            return (UrlVerdict.Blocked, $"scheme {url.Scheme} is not allowed");
        return allow.IsAllowed(url.Host)
            ? (UrlVerdict.Allowed, "")
            : (UrlVerdict.Blocked, $"{url.Host} is not on the console's host allowlist");
    }
}
