using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Skydive.Policy;

/// <summary>
/// "연결 테스트" in the settings screen: does the LLM / STT endpoint answer with the draft settings (internal-address
/// rule, TLS with the internal CA, optional key, model name), and can this PC reach a console shortcut. When TLS
/// fails because the issuer is unknown, the server's chain is returned so the operator can check the fingerprint
/// and keep that root as llm.caFile (trust on first use, never automatic).
/// </summary>
public static class EndpointProbe
{
    public sealed class Result
    {
        public bool Ok { get; set; }
        public string Summary { get; set; } = "";
        public List<string> Steps { get; } = new();
        public List<string> Models { get; } = new();
        /// <summary>Set when TLS failed on an unknown issuer: the certificate to offer as CA.</summary>
        public JsonObject? Certificate { get; set; }
        public long Ms { get; set; }

        public JsonObject ToJson() => new()
        {
            ["ok"] = Ok, ["summary"] = Summary, ["ms"] = Ms,
            ["steps"] = new JsonArray(Steps.Select(s => (JsonNode)s).ToArray()),
            ["models"] = new JsonArray(Models.Take(50).Select(s => (JsonNode)s).ToArray()),
            ["certificate"] = Certificate?.DeepClone(),
        };
    }

    /// <summary>HTTP client with the config's proxy rule and, if given, an internal CA bundle (file or PEM text).
    /// <paramref name="seen"/> receives the server chain of every TLS handshake.</summary>
    public static HttpClient Client(ConsoleConfig cfg, string baseDir, string? extraPem, TimeSpan timeout, Action<X509Certificate2, X509Chain?, SslPolicyErrors>? seen = null)
    {
        var bundle = new X509Certificate2Collection();
        if (!string.IsNullOrWhiteSpace(cfg.Llm.CaFile))
        {
            var path = ConsoleConfig.ResolvePath(cfg.Llm.CaFile, baseDir);
            if (File.Exists(path)) bundle.ImportFromPemFile(path);
        }
        if (!string.IsNullOrWhiteSpace(extraPem)) bundle.ImportFromPem(ConfigEditor.CleanPem(extraPem));
        var handler = new HttpClientHandler { UseProxy = !cfg.Llm.NoProxy };
        handler.ServerCertificateCustomValidationCallback = (_, cert, chain, errors) =>
        {
            if (cert != null) seen?.Invoke(new X509Certificate2(cert), chain, errors);
            if (errors == SslPolicyErrors.None) return true;
            if (cert == null || bundle.Count == 0 || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
            using var own = new X509Chain();
            own.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            own.ChainPolicy.CustomTrustStore.AddRange(bundle);
            own.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            if (chain != null) foreach (var e in chain.ChainElements) own.ChainPolicy.ExtraStore.Add(e.Certificate);
            return own.Build(cert);
        };
        return new HttpClient(handler) { Timeout = timeout };
    }

    /// <summary>The LLM (kind "llm") or speech (kind "stt") endpoint of a draft config.</summary>
    public static async Task<Result> TestModelEndpointAsync(ConsoleConfig cfg, string baseDir, string kind, string? key, string? extraPem, CancellationToken ct = default)
    {
        var r = new Result();
        var sw = Stopwatch.StartNew();
        bool stt = kind == "stt";
        var baseUrl = (stt ? cfg.Stt.BaseUrl : cfg.Llm.BaseUrl).Trim().TrimEnd('/');
        try
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                r.Summary = "주소가 http(s) URL이 아닙니다";
                return r;
            }
            // Same rule as start-up: the endpoint must stay inside.
            var probeCfg = ConsoleConfig.Parse(System.Text.Json.JsonSerializer.Serialize(cfg, ConsoleConfig.JsonOptions));
            if (stt) probeCfg.Llm.BaseUrl = cfg.Stt.BaseUrl;
            else probeCfg.Stt.BaseUrl = "";
            if (await probeCfg.CheckLlmEndpointAsync().ConfigureAwait(false) is { } problem)
            {
                r.Summary = problem;
                return r;
            }
            r.Steps.Add(cfg.Network.RequirePrivateLlm ? $"✓ {uri.Host}: 내부망 주소" : $"· {uri.Host}: 내부망 확인 안 함 (requirePrivateLlm 꺼짐)");

            X509Certificate2? leaf = null;
            X509Chain? lastChain = null;
            SslPolicyErrors lastErrors = SslPolicyErrors.None;
            using var http = Client(cfg, baseDir, extraPem, TimeSpan.FromSeconds(20), (c, ch, e) =>
            {
                leaf = c;
                lastErrors = e;
                lastChain = new X509Chain();
                if (ch != null) foreach (var el in ch.ChainElements) lastChain.ChainPolicy.ExtraStore.Add(new X509Certificate2(el.Certificate));
            });
            void Auth(HttpRequestMessage m)
            {
                if (string.IsNullOrEmpty(key)) return;
                m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                if (!stt && cfg.Llm.Api == "anthropic") m.Headers.Add("x-api-key", key);
            }

            HttpResponseMessage resp;
            using (var req = new HttpRequestMessage(HttpMethod.Get, baseUrl + "/models"))
            {
                Auth(req);
                try { resp = await http.SendAsync(req, ct).ConfigureAwait(false); }
                catch (HttpRequestException ex)
                {
                    r.Summary = Explain(ex, uri);
                    if (leaf != null && (lastErrors & SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                    {
                        r.Certificate = Describe(leaf, lastChain);
                        r.Summary = "TLS 인증서를 신뢰할 수 없습니다 — 사내 CA가 이 PC에 없습니다. 아래 인증서 지문을 확인한 뒤 'CA로 신뢰'를 누르세요";
                    }
                    else if (leaf != null && (lastErrors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                        r.Summary = $"TLS 인증서 이름이 {uri.Host}와 맞지 않습니다 (인증서: {leaf.GetNameInfo(X509NameType.DnsName, false)}) — 인증서에 있는 이름으로 주소를 바꾸세요";
                    return r;
                }
                catch (TaskCanceledException)
                {
                    r.Summary = $"{uri.Host}가 20초 안에 응답하지 않습니다 (방화벽·프록시 확인; 프록시를 거쳐야 하면 '프록시 사용 안 함'을 끄세요)";
                    return r;
                }
            }
            using (resp)
            {
                if (uri.Scheme == "https") r.Steps.Add(leaf != null ? $"✓ TLS: {leaf.GetNameInfo(X509NameType.SimpleName, false)} (발급: {leaf.GetNameInfo(X509NameType.SimpleName, true)})" : "✓ TLS");
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    r.Summary = string.IsNullOrEmpty(key)
                        ? $"HTTP {(int)resp.StatusCode}: 서버가 인증을 요구합니다 — API 키를 입력하세요"
                        : $"HTTP {(int)resp.StatusCode}: API 키가 거부되었습니다";
                    return r;
                }
                if (resp.IsSuccessStatusCode)
                {
                    try
                    {
                        if (JsonNode.Parse(body)?["data"] is JsonArray data)
                            foreach (var m in data) if (m?["id"]?.GetValue<string>() is { } id) r.Models.Add(id);
                    }
                    catch (System.Text.Json.JsonException) { }
                    r.Steps.Add($"✓ /models 응답 ({r.Models.Count}개 모델){(string.IsNullOrEmpty(key) ? " · 인증 없음" : " · API 키 사용")}");
                }
                else r.Steps.Add($"· /models: HTTP {(int)resp.StatusCode} (모델 목록 없이 계속 확인)");
            }
            var model = stt ? cfg.Stt.Model : cfg.Llm.Model;
            if (r.Models.Count > 0 && !r.Models.Contains(model))
            {
                r.Summary = $"모델 '{model}'이 서버에 없습니다. 목록에서 고르세요";
                return r;
            }
            if (stt)
            {
                r.Ok = true;
                r.Summary = $"음성 인식 서버 연결 정상{(r.Models.Count > 0 ? $" · 모델 {model} 있음" : "")}";
                return r;
            }

            // One tiny completion: proves the model name, the API style and the key together.
            using var chat = new HttpRequestMessage(HttpMethod.Post, baseUrl + (cfg.Llm.Api == "anthropic" ? "/messages" : "/chat/completions"));
            Auth(chat);
            if (cfg.Llm.Api == "anthropic") chat.Headers.Add("anthropic-version", "2023-06-01");
            var msg = new JsonObject
            {
                ["model"] = model,
                ["max_tokens"] = 16,
                ["messages"] = new JsonArray(new JsonObject { ["role"] = "user", ["content"] = "Reply with the single word: ok" }),
            };
            chat.Content = new StringContent(msg.ToJsonString(), Encoding.UTF8, "application/json");
            using var ans = await http.SendAsync(chat, ct).ConfigureAwait(false);
            var text = await ans.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!ans.IsSuccessStatusCode)
            {
                r.Summary = $"모델 호출 실패 HTTP {(int)ans.StatusCode}: {Trim(text)}";
                return r;
            }
            r.Steps.Add($"✓ 모델 {model} 응답 ({sw.ElapsedMilliseconds} ms)");
            r.Ok = true;
            r.Summary = $"LLM 연결 정상 — {model}, {(string.IsNullOrEmpty(key) ? "인증 없음" : "API 키 사용")}";
            return r;
        }
        catch (ArgumentException ex) { r.Summary = ex.Message; return r; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            r.Summary = "연결 실패: " + ex.Message;
            return r;
        }
        finally { r.Ms = sw.ElapsedMilliseconds; }
    }

    /// <summary>A console shortcut: in the allowlist, name resolves, TCP port answers (the browser does TLS).</summary>
    public static async Task<Result> TestConsoleUrlAsync(ConsoleConfig cfg, string url, CancellationToken ct = default)
    {
        var r = new Result();
        var sw = Stopwatch.StartNew();
        try
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) { r.Summary = "http(s) URL이 아닙니다"; return r; }
            if (!cfg.BrowserAllowlist().IsAllowed(u.Host)) { r.Summary = $"{u.Host}가 허용 호스트에 없습니다 — '네트워크' 탭에 추가하세요"; return r; }
            r.Steps.Add("✓ 허용 호스트");
            IPAddress[] addrs;
            if (IPAddress.TryParse(u.Host.Trim('[', ']'), out var ip)) addrs = new[] { ip };
            else
            {
                try { addrs = await Dns.GetHostAddressesAsync(u.Host, ct).ConfigureAwait(false); }
                catch (SocketException ex) { r.Summary = $"{u.Host} DNS 조회 실패: {ex.Message}"; return r; }
                r.Steps.Add($"✓ DNS {string.Join(", ", addrs.Take(3).Select(a => a.ToString()))}");
            }
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(5000);
            try { await tcp.ConnectAsync(addrs, u.Port, cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException)
            {
                r.Summary = $"{u.Host}:{u.Port}에 연결할 수 없습니다 (방화벽 또는 서비스 중지)";
                return r;
            }
            r.Steps.Add($"✓ {u.Host}:{u.Port} 연결");
            r.Ok = true;
            r.Summary = "접속 가능";
            return r;
        }
        finally { r.Ms = sw.ElapsedMilliseconds; }
    }

    /// <summary>The certificate to offer as CA: the top of the chain the server sent (its root, or the highest issuer).</summary>
    public static JsonObject Describe(X509Certificate2 leaf, X509Chain? sent)
    {
        var top = leaf;
        if (sent != null)
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.ExtraStore.AddRange(sent.ChainPolicy.ExtraStore);
            chain.Build(leaf);
            if (chain.ChainElements.Count > 0) top = chain.ChainElements[^1].Certificate;
        }
        bool selfSigned = top.SubjectName.RawData.AsSpan().SequenceEqual(top.IssuerName.RawData);
        return new JsonObject
        {
            ["subject"] = top.Subject,
            ["issuer"] = top.Issuer,
            ["server"] = leaf.Subject,
            ["isRoot"] = selfSigned,
            ["notAfter"] = top.NotAfter.ToString("yyyy-MM-dd"),
            ["sha256"] = string.Join(":", Convert.ToHexString(top.GetCertHash(System.Security.Cryptography.HashAlgorithmName.SHA256)).Chunk(2).Select(c => new string(c))),
            ["pem"] = top.ExportCertificatePem(),
        };
    }

    private static string Explain(HttpRequestException ex, Uri uri)
    {
        var inner = ex.InnerException;
        if (inner is SocketException se)
            return se.SocketErrorCode switch
            {
                SocketError.HostNotFound or SocketError.NoData => $"{uri.Host} DNS 조회 실패 — 주소 오타 또는 DNS 서버 확인",
                SocketError.ConnectionRefused => $"{uri.Host}:{uri.Port} 연결 거부 — 포트·서비스 확인",
                SocketError.TimedOut => $"{uri.Host}:{uri.Port} 응답 없음 — 방화벽 확인",
                _ => $"{uri.Host}:{uri.Port} 연결 실패: {se.Message}",
            };
        if (inner is System.Security.Authentication.AuthenticationException) return "TLS 연결 실패: " + inner.Message;
        return "연결 실패: " + (inner?.Message ?? ex.Message);
    }

    private static string Trim(string s)
    {
        s = s.Replace('\n', ' ').Trim();
        return s.Length > 200 ? s[..200] + "…" : s;
    }
}
