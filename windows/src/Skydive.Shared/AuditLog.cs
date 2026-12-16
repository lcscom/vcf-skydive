using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Skydive;

/// <summary>
/// Append-only audit trail of what the console did: commands, every action with its target, confirmations and
/// their answers, refusals, results. One JSON object per line, one file per day. Each line carries the SHA-256 of
/// the previous line (<c>prev</c>) and of itself (<c>hash</c>), so a removed or edited line breaks the chain
/// (<see cref="Verify"/>). Typed text is recorded as its length unless configured otherwise.
/// </summary>
public sealed class AuditLog : IDisposable
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    private readonly string _dir;
    private readonly object _lock = new();
    private readonly string _session = Guid.NewGuid().ToString("N")[..12];
    private readonly Func<DateTimeOffset> _now;
    private string? _day;
    private FileStream? _file;
    private string _prev = Genesis;
    private long _seq;

    private static readonly HashSet<string> Reserved = new() { "ts", "session", "seq", "user", "host", "type", "prev", "hash" };

    /// <summary>Applied to every string value before it is written (personal data, secrets).</summary>
    public Func<string, string>? Redact { get; set; }
    /// <summary>Every written record (one JSON line), e.g. to syslog.</summary>
    public Action<string>? Forward { get; set; }

    public string Directory => _dir;
    public string SessionId => _session;
    public string? CurrentFile { get; private set; }

    public AuditLog(string dir, Func<DateTimeOffset>? now = null)
    {
        _dir = dir;
        _now = now ?? (() => DateTimeOffset.Now);
        System.IO.Directory.CreateDirectory(dir);
    }

    /// <summary>Writes one record; never throws (an audit failure is reported through the return value).</summary>
    public bool Write(string type, IReadOnlyDictionary<string, object?> fields)
    {
        try
        {
            lock (_lock)
            {
                var now = _now();
                EnsureFile(now);
                _seq++;
                var body = Json.Write(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("ts", now.ToString("yyyy-MM-ddTHH:mm:ss.fffzzz"));
                    w.WriteString("session", _session);
                    w.WriteNumber("seq", _seq);
                    w.WriteString("user", Environment.UserDomainName + "\\" + Environment.UserName);
                    w.WriteString("host", Environment.MachineName);
                    w.WriteString("type", type);
                    foreach (var (k, v) in fields)
                    {
                        // The record's own fields cannot be overwritten by a caller's key.
                        w.WritePropertyName(Reserved.Contains(k) ? "_" + k : k);
                        var value = v is string str && Redact != null ? Redact(str) : v;
                        JsonSerializer.Serialize(w, value, value?.GetType() ?? typeof(object));
                    }
                    w.WriteString("prev", _prev);
                    w.WriteEndObject();
                });
                var hash = Sha256Hex(body);
                var line = body[..^1] + ",\"hash\":\"" + hash + "\"}\n";
                var bytes = Encoding.UTF8.GetBytes(line);
                _file!.Write(bytes);
                _file.Flush(true);
                _prev = hash;
                Forward?.Invoke(line.TrimEnd('\n'));
                return true;
            }
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool Write(string type, params (string Key, object? Value)[] fields)
        => Write(type, fields.ToDictionary(f => f.Key, f => f.Value));

    private void EnsureFile(DateTimeOffset now)
    {
        var day = now.ToString("yyyy-MM-dd");
        if (day == _day && _file != null) return;
        _file?.Dispose();
        _day = day;
        CurrentFile = Path.Combine(_dir, $"audit-{day}.jsonl");
        // A new day continues the chain of the latest earlier day, so removing a whole day file is detectable too.
        _prev = LastHash(CurrentFile) ?? PreviousDayHash(_dir, Path.GetFileName(CurrentFile)) ?? Genesis;
        // Append only; others may read while the console runs.
        _file = new FileStream(CurrentFile, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    private static string? PreviousDayHash(string dir, string fileName)
    {
        var earlier = System.IO.Directory.GetFiles(dir, "audit-*.jsonl").Select(Path.GetFileName)
            .Where(n => string.CompareOrdinal(n, fileName) < 0).OrderBy(n => n, StringComparer.Ordinal).LastOrDefault();
        return earlier == null ? null : LastHash(Path.Combine(dir, earlier));
    }

    private static string? LastHash(string path)
    {
        if (!File.Exists(path)) return null;
        string? last = null;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var r = new StreamReader(fs, Encoding.UTF8))
        {
            string? line;
            while ((line = r.ReadLine()) != null) if (line.Length > 0) last = line;
        }
        if (last == null) return null;
        try { return JsonDocument.Parse(last).RootElement.GetProperty("hash").GetString(); }
        catch (Exception) { return null; }
    }

    /// <summary>Reads a day file while the console may still be appending to it. On Windows a plain
    /// File.ReadLines fails with a sharing violation against the open writer; this opens it ReadWrite-shared.</summary>
    public static IEnumerable<string> ReadLinesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var r = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = r.ReadLine()) != null) yield return line;
    }

    public static string Sha256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    /// <summary>Checks a day file: every line's hash matches its content and its prev matches the line before.
    /// Returns (ok, lines checked, first problem).</summary>
    /// <summary>Checks a day file: every line's hash matches its content and each prev matches the line before.
    /// <paramref name="firstPrev"/>: what the first line must point at (the previous day's last hash); null accepts
    /// whatever the first line says (a single file checked on its own). Screenshots it records are re-hashed when
    /// their files are present (<paramref name="checkShots"/>): a replaced picture is a problem, a missing one too.</summary>
    public static (bool Ok, int Lines, string? Problem) Verify(string path, string? firstPrev = null, bool checkShots = true)
    {
        var r = VerifyFile(path, firstPrev, checkShots);
        return (r.Ok, r.Lines, r.Problem);
    }

    public sealed record FileResult(string File, bool Ok, int Lines, int Shots, string? Problem, string? FirstPrev, string? LastHash);

    private static FileResult VerifyFile(string path, string? firstPrev, bool checkShots)
    {
        string? prev = firstPrev, first = null, last = null;
        int n = 0, shots = 0;
        foreach (var line in ReadLinesShared(path))
        {
            if (line.Length == 0) continue;
            n++;
            const string marker = ",\"hash\":\"";
            int i = line.LastIndexOf(marker, StringComparison.Ordinal);
            if (i < 0 || !line.EndsWith("\"}")) return new(path, false, n, shots, $"line {n}: no hash", first, last);
            var body = line[..i] + "}";
            var hash = line[(i + marker.Length)..^2];
            if (Sha256Hex(body) != hash) return new(path, false, n, shots, $"line {n}: content does not match its hash", first, last);
            JsonElement root;
            try { root = JsonDocument.Parse(body).RootElement; }
            catch (JsonException) { return new(path, false, n, shots, $"line {n}: not JSON", first, last); }
            var p = root.GetProperty("prev").GetString();
            if (n == 1) first = p;
            if (prev != null && p != prev) return new(path, false, n, shots, n == 1 ? "first line does not continue the previous day (a day file was removed or replaced)" : $"line {n}: chain broken (a line before it was removed or changed)", first, last);
            if (checkShots && root.TryGetProperty("type", out var t) && t.GetString() == "screenshot"
                && root.TryGetProperty("dir", out var d) && root.TryGetProperty("shot", out var sh) && root.TryGetProperty("sha256", out var expect))
            {
                shots++;
                var file = Path.Combine(d.GetString() ?? "", sh.GetString() ?? "");
                if (!File.Exists(file)) return new(path, false, n, shots, $"line {n}: screenshot {sh.GetString()} is missing", first, last);
                var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
                if (actual != expect.GetString()) return new(path, false, n, shots, $"line {n}: screenshot {sh.GetString()} was changed", first, last);
            }
            prev = hash;
            last = hash;
        }
        return new(path, true, n, shots, null, first, last);
    }

    /// <summary>Checks every day file of an audit folder in order, including the links between days.</summary>
    public static List<FileResult> VerifyDirectory(string dir, bool checkShots = true)
    {
        var results = new List<FileResult>();
        string? expected = null;
        bool firstFile = true;
        foreach (var f in System.IO.Directory.GetFiles(dir, "audit-*.jsonl").OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal))
        {
            // The oldest file may continue a day that was archived away: accept its first link as is.
            var r = VerifyFile(f, firstFile ? null : expected, checkShots);
            results.Add(r);
            firstFile = false;
            expected = r.LastHash ?? expected;
        }
        return results;
    }

    public void Dispose()
    {
        lock (_lock) { _file?.Dispose(); _file = null; }
    }
}
