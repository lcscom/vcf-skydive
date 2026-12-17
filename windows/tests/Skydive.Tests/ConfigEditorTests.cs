using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;
using Skydive.Policy;

public static partial class Tests
{
    static (string Dir, string Target) ConfigCopy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "skydive-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var target = Path.Combine(dir, "console.json");
        File.Copy(Path.Combine(RepoRoot(), "config", "console.json"), target);
        return (dir, target);
    }

    public static void T_Settings_Save_Keeps_Comments_Backs_Up_And_Lists_Changes()
    {
        var (dir, target) = ConfigCopy();
        try
        {
            var draft = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            draft["llm"]!["baseUrl"] = "https://kr-pais.rangers.lab/api/v1/compatibility/openai/v1";
            draft["llm"]!["model"] = "gemma-4-26b-a4b-gptq-comp";
            draft["network"]!["allowedHosts"]!.AsArray().Add(".rangers.lab");
            var changes = ConfigEditor.Apply(ConfigEditor.Payload(draft, null), target, RepoRoot());
            A.True(changes.Any(c => c.StartsWith("llm.baseUrl: ")), string.Join(" / ", changes));
            A.True(changes.Any(c => c.StartsWith("network.allowedHosts: ")), "list change listed");
            A.Eq(3, changes.Count, "only what changed");
            var text = File.ReadAllText(target);
            A.True(text.StartsWith("  // Skydive VCF Console", StringComparison.Ordinal) || text.TrimStart().StartsWith("//"), "header comment kept");
            A.Contains(text, "변경요청 번호"); // Korean stays readable, not \uXXXX
            var back = ConsoleConfig.Load(target);
            A.Eq("gemma-4-26b-a4b-gptq-comp", back.Llm.Model);
            A.True(back.Network.AllowedHosts.Contains(".rangers.lab"), "list saved");
            A.Eq(ConsoleConfig.Load(Path.Combine(RepoRoot(), "config", "console.json")).Runbooks.Count, back.Runbooks.Count, "runbooks untouched");
            A.Eq(1, Directory.GetFiles(Path.Combine(dir, "backup"), "console-*.json").Length, "one backup");
            // Saving the same thing again changes nothing.
            A.Eq(0, ConfigEditor.Apply(ConfigEditor.Payload(ConfigEditor.ToEditable(back), null), target, RepoRoot()).Count, "idempotent");
        }
        finally { Cleanup(dir); }
    }

    public static void T_Settings_Refuse_Invalid_Config_And_Leave_File_Alone()
    {
        var (dir, target) = ConfigCopy();
        try
        {
            var before = File.ReadAllText(target);
            var draft = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            draft["network"]!["allowedHosts"] = new JsonArray("*");
            draft["llm"]!["baseUrl"] = "http://8.8.8.8/v1";
            var (errors, _) = ConfigEditor.Validate(draft, RepoRoot(), null, target);
            A.True(errors.Count >= 2, string.Join(" / ", errors));
            A.Throws<InvalidOperationException>(() => ConfigEditor.Apply(ConfigEditor.Payload(draft, null), target, RepoRoot()));
            A.Eq(before, File.ReadAllText(target), "file untouched");
            A.False(Directory.Exists(Path.Combine(dir, "backup")), "no backup for a refused save");
            // A console shortcut outside the allowlist is a warning, a broken one an error.
            var d2 = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            d2["endpoints"]!.AsArray().Add(new JsonObject { ["name"] = "외부", ["url"] = "https://example.com/", ["kind"] = "other" });
            d2["endpoints"]!.AsArray().Add(new JsonObject { ["name"] = "깨짐", ["url"] = "vc01", ["kind"] = "vcenter" });
            var (e2, w2) = ConfigEditor.Validate(d2, RepoRoot(), null, target);
            A.True(w2.Any(w => w.Contains("example.com")), string.Join(" / ", w2));
            A.True(e2.Any(e => e.Contains("깨짐")), string.Join(" / ", e2));
            // A wrong type is reported, not thrown.
            var d3 = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            d3["llm"]!["maxSteps"] = "many";
            A.True(ConfigEditor.Validate(d3, RepoRoot(), null, target).Errors.Any(e => e.StartsWith("설정 형식 오류")), "type error");
        }
        finally { Cleanup(dir); }
    }

    public static void T_Settings_Ca_Certificate_Saved_Beside_Config_Without_Private_Key()
    {
        var (dir, target) = ConfigCopy();
        try
        {
            using var key = RSA.Create(2048);
            var req = new CertificateRequest("CN=Rangers Lab Root CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
            var pemWithKey = ca.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem();
            var clean = ConfigEditor.CleanPem(pemWithKey);
            A.False(clean.Contains("PRIVATE"), "private key dropped");
            A.Throws<ArgumentException>(() => ConfigEditor.CleanPem(key.ExportPkcs8PrivateKeyPem()));
            A.Throws<ArgumentException>(() => ConfigEditor.CleanPem("-----BEGIN CERTIFICATE-----\nnot base64\n-----END CERTIFICATE-----"));

            var draft = ConfigEditor.ToEditable(ConsoleConfig.Load(target));
            var changes = ConfigEditor.Apply(ConfigEditor.Payload(draft, pemWithKey), target, RepoRoot());
            var caPath = ConfigEditor.CaPathFor(target);
            A.True(File.Exists(caPath), "ca written");
            A.False(File.ReadAllText(caPath).Contains("PRIVATE"), "no key on disk");
            var back = ConsoleConfig.Load(target);
            A.Eq(caPath, back.Llm.CaFile);
            A.Eq(0, back.Validate(RepoRoot()).Errors.Count(e => e.Contains("caFile")), "caFile resolves");
            A.True(changes.Any(c => c.StartsWith("llm.caFile")), string.Join(" / ", changes));
            // The probe trusts the saved CA for a chain error.
            using var http = EndpointProbe.Client(back, RepoRoot(), null, TimeSpan.FromSeconds(1));
        }
        finally { Cleanup(dir); }
    }

    public static void T_Settings_Payload_Hash_And_Diff_Labels()
    {
        var a = new JsonObject { ["llm"] = new JsonObject { ["model"] = "a", ["maxSteps"] = 30 }, ["runbooks"] = new JsonArray(1, 2), ["hosts"] = new JsonArray(".vcf.local", "192.168.0.0/16") };
        var b = new JsonObject { ["llm"] = new JsonObject { ["model"] = "b", ["maxSteps"] = 30 }, ["runbooks"] = new JsonArray(1, 2, 3), ["hosts"] = new JsonArray(".vcf.local", ".rangers.lab") };
        var d = ConfigEditor.Diff(a, b);
        A.Eq(3, d.Count);
        A.Contains(d[0], "llm.model: \"a\" → \"b\"");
        A.Contains(d[1], "runbooks: [2개] → [3개]");
        A.Eq("hosts: +.rangers.lab, −192.168.0.0/16", d[2]);
        var p1 = ConfigEditor.Payload(b, null);
        A.Eq(ConfigEditor.Sha256(p1), ConfigEditor.Sha256(ConfigEditor.Payload(b, null)), "stable hash");
        A.False(ConfigEditor.Sha256(p1) == ConfigEditor.Sha256(ConfigEditor.Payload(a, null)), "hash follows content");
    }
}
