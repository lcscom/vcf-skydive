using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Skydive.Console;

/// <summary>Serves a <see cref="ScriptedLlm"/> as an OpenAI-compatible endpoint on loopback (streaming chat
/// completions and /models), so the real agent core talks to it exactly as it would to PAIS or vLLM.</summary>
public sealed class ScriptedLlmServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    public ScriptedLlm Llm { get; }
    public string BaseUrl { get; }

    private ScriptedLlmServer(WebApplication app, ScriptedLlm llm, string baseUrl)
    {
        _app = app;
        Llm = llm;
        BaseUrl = baseUrl;
    }

    public static async Task<ScriptedLlmServer> StartAsync(ScriptedLlm llm)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = b.Build();
        app.MapGet("/v1/models", () => Results.Json(new { data = new[] { new { id = "scripted", @object = "model" } }, @object = "list" }));
        app.MapPost("/v1/chat/completions", async (HttpContext ctx) =>
        {
            var body = await new StreamReader(ctx.Request.Body, Encoding.UTF8).ReadToEndAsync();
            var req = JsonNode.Parse(body) ?? new JsonObject();
            var reply = llm.Respond(req);
            if (req["stream"]?.GetValue<bool>() != true)
                return Results.Json(new
                {
                    id = "chatcmpl-scripted", @object = "chat.completion", created = 0, model = "scripted",
                    choices = new[] { new { index = 0, message = new { role = "assistant", content = reply }, finish_reason = "stop" } },
                    usage = new { prompt_tokens = 0, completion_tokens = 0, total_tokens = 0 },
                });
            ctx.Response.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            foreach (var f in ScriptedLlm.SseFrames(reply))
            {
                await ctx.Response.WriteAsync(f);
                await ctx.Response.Body.FlushAsync();
            }
            return Results.Empty;
        });
        await app.StartAsync();
        var port = new Uri(app.Urls.First()).Port;
        return new ScriptedLlmServer(app, llm, $"http://127.0.0.1:{port}/v1");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
