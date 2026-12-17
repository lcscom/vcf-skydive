using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Skydive;

/// <summary>An evidence package (증적 패키지) for one console session: everything an auditor needs in one zip,
/// checkable offline with <c>SkydiveVcf.exe --verify-evidence</c>.
/// <list type="bullet">
/// <item><c>report.md</c>: the change report (변경 작업 결과서).</item>
/// <item><c>audit/session.jsonl</c>: the session's own audit records, byte for byte as in the audit log. Each line
/// carries its SHA-256; the session's <c>seq</c> numbers run without gaps, so a removed line shows; the manifest
/// names the last line's hash, which can be found in the machine's append-only audit chain.</item>
/// <item><c>shots/</c>: every screenshot and <c>timeline.html</c>; each picture's hash is in the audit records.</item>
/// <item><c>manifest.json</c>: files with sizes and SHA-256, audit summary, change tickets and plans.</item>
/// </list></summary>
public static class Evidence
{
    public const string Format = "skydive-evidence/1";

    public sealed record Result(string Path, int Files, int AuditLines, int Shots, string ManifestSha256, string? LastHash);

    /// <summary>The session's audit lines from every day file, in order (a session may run past midnight).</summary>
    public static List<string> SessionLines(string auditDir, string session)
    {
        var lines = new List<string>();
        if (!Directory.Exists(auditDir)) return lines;
        var needle = "\"session\":\"" + session + "\"";
        foreach (var f in Directory.GetFiles(auditDir, "audit-*.jsonl").OrderBy(Path.GetFileName, StringComparer.Ordinal))
            foreach (var line in AuditLog.ReadLinesShared(f))
                if (line.Length > 0 && line.Contains(needle, StringComparison.Ordinal)) lines.Add(line);
        return lines;
    }

    public static Result Build(string auditDir, string session, string? shotsDir, string reportMarkdown, string? timelineHtml,
                               string outZip, IReadOnlyDictionary<string, string?>? info = null)
    {
        var lines = SessionLines(auditDir, session);
        if (lines.Count == 0) throw new InvalidOperationException("이 세션의 감사 기록이 없습니다");
        var files = new JsonArray();
        int shots = 0;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outZip))!);
        var tmp = outZip + ".partial";
        string manifestSha;
        string? lastHash = null;
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            void Add(string path, byte[] bytes)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                using (var s = entry.Open()) s.Write(bytes);
                files.Add(new JsonObject { ["path"] = path, ["bytes"] = bytes.Length, ["sha256"] = Hex(SHA256.HashData(bytes)) });
            }
            Add("report.md", Encoding.UTF8.GetBytes(reportMarkdown));
            Add("audit/session.jsonl", Encoding.UTF8.GetBytes(string.Join("\n", lines) + "\n"));
            if (shotsDir != null && Directory.Exists(shotsDir))
            {
                foreach (var f in Directory.GetFiles(shotsDir, "*.jpg").OrderBy(Path.GetFileName, StringComparer.Ordinal))
                {
                    Add("shots/" + Path.GetFileName(f), ReadShared(f));
                    shots++;
                }
            }
            if (timelineHtml != null) Add("shots/timeline.html", Encoding.UTF8.GetBytes(timelineHtml));

            var audit = Summarise(lines);
            lastHash = audit["lastHash"]?.GetValue<string>();
            var manifest = new JsonObject
            {
                ["format"] = Format,
                ["session"] = session,
                ["created"] = DateTimeOffset.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                ["files"] = files,
                ["audit"] = audit,
            };
            if (info != null) foreach (var (k, v) in info) manifest[k] = v;
            var mbytes = Encoding.UTF8.GetBytes(manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver() }));
            manifestSha = Hex(SHA256.HashData(mbytes));
            var m = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
            using (var s = m.Open()) s.Write(mbytes);
            var ms = zip.CreateEntry("manifest.json.sha256", CompressionLevel.Optimal);
            using (var s = ms.Open()) s.Write(Encoding.ASCII.GetBytes(manifestSha + "  manifest.json\n"));
        }
        File.Move(tmp, outZip, overwrite: true);
        return new Result(outZip, files.Count, lines.Count, shots, manifestSha, lastHash);
    }

    /// <summary>Audit summary for the manifest: lines, seq range and gaps, tickets, plans, last hash.</summary>
    private static JsonObject Summarise(List<string> lines)
    {
        long first = -1, last = -1;
        bool contiguous = true;
        var tickets = new SortedSet<string>(StringComparer.Ordinal);
        var plans = new JsonArray();
        string? lastHash = null;
        foreach (var line in lines)
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            var seq = e.GetProperty("seq").GetInt64();
            if (first < 0) first = seq;
            else if (seq != last + 1) contiguous = false;
            last = seq;
            lastHash = e.GetProperty("hash").GetString();
            if (e.TryGetProperty("ticket", out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } tk) tickets.Add(tk);
            if (e.GetProperty("type").GetString() is "plan" or "plan_approved" or "plan_rejected" or "plan_executed")
                plans.Add(new JsonObject
                {
                    ["type"] = e.GetProperty("type").GetString(),
                    ["planId"] = e.TryGetProperty("planId", out var pid) ? pid.GetString() : null,
                    ["sha256"] = e.TryGetProperty("planSha256", out var ps) ? ps.GetString() : null,
                    ["at"] = e.GetProperty("ts").GetString(),
                });
        }
        var tk2 = new JsonArray();
        foreach (var t in tickets) tk2.Add(t);
        return new JsonObject
        {
            ["lines"] = lines.Count, ["firstSeq"] = first, ["lastSeq"] = last, ["seqContiguous"] = contiguous,
            ["lastHash"] = lastHash, ["tickets"] = tk2, ["plans"] = plans,
        };
    }

    public sealed record Check(bool Ok, List<string> Problems, List<string> Facts);

    /// <summary>Checks a package offline: manifest hash, every file's size and hash, every audit line's own hash,
    /// one session, no seq gaps, and every screenshot named in the audit records present with its recorded hash.</summary>
    public static Check Verify(string zipPath)
    {
        var problems = new List<string>();
        var facts = new List<string>();
        using var zip = ZipFile.OpenRead(zipPath);
        byte[] Read(ZipArchiveEntry e)
        {
            using var s = e.Open();
            using var m = new MemoryStream();
            s.CopyTo(m);
            return m.ToArray();
        }
        var me = zip.GetEntry("manifest.json");
        if (me == null) return new(false, new() { "manifest.json이 없습니다" }, facts);
        var mbytes = Read(me);
        var msha = Hex(SHA256.HashData(mbytes));
        if (zip.GetEntry("manifest.json.sha256") is { } se)
        {
            var recorded = Encoding.ASCII.GetString(Read(se)).Split(' ')[0].Trim();
            if (recorded != msha) problems.Add("manifest.json이 바뀌었습니다 (manifest.json.sha256 불일치)");
        }
        facts.Add("manifest SHA-256 " + msha);
        var manifest = JsonNode.Parse(mbytes)!.AsObject();
        if (manifest["format"]?.GetValue<string>() != Format) problems.Add("알 수 없는 패키지 형식");
        var session = manifest["session"]?.GetValue<string>() ?? "";
        var listed = new HashSet<string>(StringComparer.Ordinal) { "manifest.json", "manifest.json.sha256" };
        var shotsInZip = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in manifest["files"]!.AsArray())
        {
            var path = f!["path"]!.GetValue<string>();
            listed.Add(path);
            var entry = zip.GetEntry(path);
            if (entry == null) { problems.Add($"{path}: 패키지에 없습니다"); continue; }
            var bytes = Read(entry);
            var sha = Hex(SHA256.HashData(bytes));
            if (bytes.Length != f["bytes"]!.GetValue<int>() || sha != f["sha256"]!.GetValue<string>()) problems.Add($"{path}: 내용이 바뀌었습니다");
            if (path.StartsWith("shots/", StringComparison.Ordinal) && path.EndsWith(".jpg", StringComparison.Ordinal)) shotsInZip[path[6..]] = sha;
        }
        foreach (var e in zip.Entries)
            if (!listed.Contains(e.FullName)) problems.Add($"{e.FullName}: manifest에 없는 파일이 들어 있습니다");

        var ae = zip.GetEntry("audit/session.jsonl");
        int n = 0, shotsChecked = 0;
        if (ae == null) problems.Add("audit/session.jsonl이 없습니다");
        else
        {
            long last = -1;
            string? lastHash = null;
            foreach (var line in Encoding.UTF8.GetString(Read(ae)).Split('\n'))
            {
                if (line.Length == 0) continue;
                n++;
                const string marker = ",\"hash\":\"";
                int i = line.LastIndexOf(marker, StringComparison.Ordinal);
                if (i < 0 || !line.EndsWith("\"}", StringComparison.Ordinal)) { problems.Add($"감사 {n}행: 해시가 없습니다"); continue; }
                var body = line[..i] + "}";
                var hash = line[(i + marker.Length)..^2];
                if (AuditLog.Sha256Hex(body) != hash) { problems.Add($"감사 {n}행: 내용이 해시와 다릅니다"); continue; }
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                if (r.GetProperty("session").GetString() != session) problems.Add($"감사 {n}행: 다른 세션의 기록입니다");
                var seq = r.GetProperty("seq").GetInt64();
                if (last >= 0 && seq != last + 1) problems.Add($"감사 {n}행: seq {last} 다음이 {seq}입니다 (기록이 빠졌습니다)");
                last = seq;
                lastHash = hash;
                if (r.GetProperty("type").GetString() == "screenshot" && r.TryGetProperty("shot", out var sh) && r.TryGetProperty("sha256", out var expect))
                {
                    shotsChecked++;
                    var name = sh.GetString() ?? "";
                    if (!shotsInZip.TryGetValue(name, out var got)) problems.Add($"스크린샷 {name}: 패키지에 없습니다");
                    else if (got != expect.GetString()) problems.Add($"스크린샷 {name}: 감사 기록의 해시와 다릅니다");
                }
            }
            var mAudit = manifest["audit"]?.AsObject();
            if (mAudit?["lines"]?.GetValue<int>() != n) problems.Add("감사 기록 행 수가 manifest와 다릅니다");
            if (mAudit?["lastHash"]?.GetValue<string>() != lastHash) problems.Add("마지막 감사 해시가 manifest와 다릅니다");
            facts.Add($"감사 기록 {n}행 (seq {mAudit?["firstSeq"]}–{mAudit?["lastSeq"]}), 마지막 해시 {lastHash}");
            if (mAudit?["tickets"] is JsonArray t && t.Count > 0) facts.Add("변경요청 번호: " + string.Join(", ", t.Select(x => x!.GetValue<string>())));
            if (mAudit?["plans"] is JsonArray p && p.Count > 0) facts.Add($"변경 계획 기록 {p.Count}건");
        }
        facts.Add($"스크린샷 {shotsChecked}장 해시 대조");
        facts.Insert(0, $"세션 {session} · 파일 {listed.Count - 2}개");
        return new(problems.Count == 0, problems, facts);
    }

    private static byte[] ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var m = new MemoryStream();
        fs.CopyTo(m);
        return m.ToArray();
    }

    private static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
}
