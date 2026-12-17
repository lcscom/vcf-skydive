using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive.Policy;

/// <summary>
/// The settings screen's model: the managed console.json as an editable JSON object, checks on a draft, a readable
/// list of what changed, and the write itself (backup first, atomic replace, internal CA certificate beside it).
/// The write runs either in the console (a config the user may write, e.g. a portable copy) or in a short elevated
/// run of the same executable (<c>--apply-config</c>) after a UAC prompt, so the managed file stays admin-only.
/// </summary>
public static class ConfigEditor
{
    /// <summary>Where a certificate pasted or fetched in the settings screen is kept, relative to the config's folder.</summary>
    public const string CaFolder = "ca", CaFileName = "llm-ca.pem";
    public const int KeepBackups = 20;

    private static readonly JsonSerializerOptions Out = new(ConsoleConfig.JsonOptions) { WriteIndented = true };

    /// <summary>Every known setting with its current value (defaults filled in for keys the file leaves out).</summary>
    public static JsonObject ToEditable(ConsoleConfig cfg) =>
        JsonSerializer.SerializeToNode(cfg, ConsoleConfig.JsonOptions)!.AsObject();

    /// <summary>The draft as the console will read it; throws <see cref="JsonException"/> on a wrong type.</summary>
    public static ConsoleConfig Parse(JsonObject draft) => ConsoleConfig.Parse(draft.ToJsonString());

    /// <summary>Path a pasted CA certificate gets for this config file.</summary>
    public static string CaPathFor(string configPath) => Path.Combine(Path.GetDirectoryName(configPath) ?? ".", CaFolder, CaFileName);

    /// <summary>The console's own checks plus what only matters when editing (consoles outside the allowlist, a
    /// certificate that does not parse). A CA certificate that comes with the draft counts as present.</summary>
    public static (List<string> Errors, List<string> Warnings) Validate(JsonObject draft, string baseDir, string? caPem, string? configPath)
    {
        ConsoleConfig cfg;
        try { cfg = Parse(draft); }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
        {
            return (new List<string> { "설정 형식 오류: " + ex.Message }, new List<string>());
        }
        var (errors, warnings) = cfg.Validate(baseDir);
        if (!string.IsNullOrWhiteSpace(caPem))
        {
            var pending = configPath != null ? CaPathFor(configPath) : null;
            errors.RemoveAll(e => e.StartsWith("llm.caFile: file not found", StringComparison.Ordinal)
                                  && pending != null && string.Equals(ConsoleConfig.ResolvePath(cfg.Llm.CaFile, baseDir), pending, StringComparison.OrdinalIgnoreCase));
            try { CleanPem(caPem); }
            catch (ArgumentException ex) { errors.Add(ex.Message); }
        }
        var allow = cfg.BrowserAllowlist();
        foreach (var ep in cfg.Endpoints)
        {
            if (string.IsNullOrWhiteSpace(ep.Name)) errors.Add("콘솔 바로가기에 이름이 없는 항목이 있습니다");
            if (!Uri.TryCreate(ep.Url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                errors.Add($"콘솔 바로가기 '{ep.Name}'의 주소가 http(s) URL이 아닙니다: {ep.Url}");
            else if (!allow.IsEmpty && !allow.IsAllowed(u.Host))
                warnings.Add($"콘솔 바로가기 '{ep.Name}'({u.Host})가 허용 호스트에 없어 열 수 없습니다");
        }
        if (cfg.Endpoints.GroupBy(e => e.Name).Any(g => g.Count() > 1)) warnings.Add("콘솔 바로가기 이름이 겹칩니다");
        return (errors, warnings);
    }

    /// <summary>Changed settings as "path: old → new" (lists and objects shortened), for the confirmation and the audit.</summary>
    public static List<string> Diff(JsonNode? before, JsonNode? after, string path = "")
    {
        var changes = new List<string>();
        if (before is JsonObject bo && after is JsonObject ao)
        {
            foreach (var key in bo.Select(p => p.Key).Union(ao.Select(p => p.Key)))
                changes.AddRange(Diff(bo[key], ao[key], path.Length == 0 ? key : path + "." + key));
            return changes;
        }
        var b = before?.ToJsonString() ?? "null";
        var a = after?.ToJsonString() ?? "null";
        if (b == a) return changes;
        // Lists of words (hosts, programs, change windows): say what was added and removed.
        if (before is JsonArray ba && after is JsonArray aa && ba.Concat(aa).All(n => n is JsonValue v && v.TryGetValue<string>(out _)))
        {
            var bs = ba.Select(n => n!.GetValue<string>()).ToList();
            var asl = aa.Select(n => n!.GetValue<string>()).ToList();
            var added = asl.Except(bs).ToList();
            var removed = bs.Except(asl).ToList();
            var parts = added.Select(x => "+" + x).Concat(removed.Select(x => "−" + x)).ToList();
            changes.Add($"{path}: {(parts.Count == 0 ? "순서 변경" : string.Join(", ", parts.Take(12)) + (parts.Count > 12 ? $" 외 {parts.Count - 12}개" : ""))}");
            return changes;
        }
        changes.Add($"{path}: {Short(before)} → {Short(after)}");
        return changes;
    }

    private static string Short(JsonNode? n) => n switch
    {
        null => "(없음)",
        JsonArray arr => $"[{arr.Count}개]",
        JsonObject o => $"{{{o.Count}개 항목}}",
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 80 ? "\"" + s[..77] + "…\"" : "\"" + s + "\"",
        _ => n.ToJsonString(),
    };

    /// <summary>The file text: the original's leading // comment lines, then the indented JSON (Korean kept readable).</summary>
    public static string Render(JsonObject draft, string? previousText)
    {
        var sb = new StringBuilder();
        if (previousText != null)
            foreach (var line in previousText.Replace("\r\n", "\n").Split('\n'))
            {
                if (!line.TrimStart().StartsWith("//", StringComparison.Ordinal)) break;
                sb.Append(line.TrimEnd()).Append("\r\n");
            }
        sb.Append(draft.ToJsonString(Out).Replace("\n", "\r\n")).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>Keeps only CERTIFICATE blocks of a PEM text (never a private key) and checks they parse.</summary>
    public static string CleanPem(string pem)
    {
        var blocks = new List<string>();
        int at = 0;
        const string begin = "-----BEGIN CERTIFICATE-----", end = "-----END CERTIFICATE-----";
        while ((at = pem.IndexOf(begin, at, StringComparison.Ordinal)) >= 0)
        {
            int stop = pem.IndexOf(end, at, StringComparison.Ordinal);
            if (stop < 0) break;
            blocks.Add(pem.Substring(at, stop + end.Length - at).Replace("\r", ""));
            at = stop + end.Length;
        }
        if (blocks.Count == 0) throw new ArgumentException("인증서(PEM)에 -----BEGIN CERTIFICATE----- 블록이 없습니다");
        var text = string.Join("\n", blocks) + "\n";
        try
        {
            var coll = new X509Certificate2Collection();
            coll.ImportFromPem(text);
            if (coll.Count != blocks.Count) throw new ArgumentException("인증서(PEM)를 읽지 못했습니다");
        }
        catch (CryptographicException ex) { throw new ArgumentException("인증서(PEM)를 읽지 못했습니다: " + ex.Message); }
        return text;
    }

    /// <summary>The payload the console hands to the elevated writer: the draft and an optional CA certificate.</summary>
    public static byte[] Payload(JsonObject draft, string? caPem) =>
        Encoding.UTF8.GetBytes(new JsonObject { ["config"] = draft.DeepClone(), ["caPem"] = caPem }.ToJsonString());

    public static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Checks and writes a payload to <paramref name="target"/>: the CA certificate (if any) to ca\llm-ca.pem with
    /// llm.caFile pointing at it, a timestamped backup of the old file in backup\, then an atomic replace.
    /// Returns the list of changes; throws <see cref="InvalidOperationException"/> with a message for the user.</summary>
    public static List<string> Apply(byte[] payload, string target, string baseDir)
    {
        JsonObject root, draft;
        try
        {
            root = JsonNode.Parse(payload)?.AsObject() ?? throw new InvalidOperationException("빈 설정");
            draft = root["config"]?.AsObject() ?? throw new InvalidOperationException("설정이 없습니다");
        }
        catch (JsonException ex) { throw new InvalidOperationException("설정을 읽지 못했습니다: " + ex.Message); }
        var caPem = root["caPem"]?.GetValue<string>();
        target = Path.GetFullPath(target);
        var dir = Path.GetDirectoryName(target) ?? throw new InvalidOperationException("설정 폴더를 알 수 없습니다");
        if (!string.IsNullOrWhiteSpace(caPem))
            (draft["llm"] as JsonObject ?? throw new InvalidOperationException("llm 항목이 없습니다"))["caFile"] = CaPathFor(target);

        var (errors, _) = Validate(draft, baseDir, caPem, target);
        if (errors.Count > 0) throw new InvalidOperationException("설정 오류로 저장하지 않았습니다:\n- " + string.Join("\n- ", errors));

        string? previous = File.Exists(target) ? File.ReadAllText(target) : null;
        List<string> changes;
        try
        {
            var before = previous != null ? ToEditable(ConsoleConfig.Parse(previous)) : null;
            changes = Diff(before, draft);
        }
        catch (JsonException) { changes = new List<string> { "(이전 설정을 읽지 못해 전체를 새로 씀)" }; }

        if (!string.IsNullOrWhiteSpace(caPem))
        {
            var caPath = CaPathFor(target);
            Directory.CreateDirectory(Path.GetDirectoryName(caPath)!);
            var pem = CleanPem(caPem);
            if (!File.Exists(caPath) || File.ReadAllText(caPath) != pem)
            {
                WriteAtomic(caPath, pem);
                changes.Add("llm.caFile 인증서 저장: " + caPath);
            }
        }
        if (previous != null)
        {
            var backups = Path.Combine(dir, "backup");
            Directory.CreateDirectory(backups);
            File.Copy(target, Path.Combine(backups, $"console-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json"), true);
            foreach (var old in Directory.GetFiles(backups, "console-*.json").OrderByDescending(f => f, StringComparer.Ordinal).Skip(KeepBackups))
                try { File.Delete(old); } catch (IOException) { }
        }
        WriteAtomic(target, Render(draft, previous));
        return changes;
    }

    /// <summary>Temp file in the same folder (inherits its permissions), then a rename over the old file.</summary>
    private static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".new";
        File.WriteAllText(tmp, text, new UTF8Encoding(false));
        File.Move(tmp, path, true);
    }
}
