using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace RedStar.UnitTest.Agent.Fakes;

/// <summary>One message of a chat-completions request, flattened for scripts.</summary>
/// <param name="Role">system, developer, user, assistant or tool.</param>
/// <param name="Text">The message text (a tool message's result).</param>
/// <param name="ToolCalls">An assistant message's tool calls.</param>
/// <param name="ToolCallId">A tool message's call id.</param>
internal sealed record ModelMessage(string Role, string Text, IReadOnlyList<ModelToolCall> ToolCalls, string? ToolCallId);

/// <summary>A tool call in a request (from an assistant message) or in a scripted answer.</summary>
internal sealed record ModelToolCall(string Id, string Name, string Arguments);

/// <summary>A tool the request declares: its name, description and JSON-schema parameters.</summary>
internal sealed record ModelTool(string Name, string Description, string Parameters);

/// <summary>One chat-completions request as a script sees it.</summary>
internal sealed record ModelRequest(string Model, IReadOnlyList<ModelMessage> Messages, CancellationToken Aborted)
{
    /// <summary>The tools the caller declared for this request.</summary>
    public IReadOnlyList<ModelTool> Tools { get; init; } = [];

    /// <summary>The system/developer instructions, joined.</summary>
    public string Instructions =>
        string.Join("\n", Messages.Where(m => m.Role is "system" or "developer").Select(m => m.Text));

    /// <summary>The name of the tool a tool message answers, from the assistant message that called it.</summary>
    public string? ToolNameOf(ModelMessage toolMessage) =>
        Messages.SelectMany(m => m.ToolCalls).FirstOrDefault(c => c.Id == toolMessage.ToolCallId)?.Name;
}

/// <summary>A scripted answer: text, or tool calls.</summary>
internal sealed record ModelAnswer(string Text, IReadOnlyList<ModelToolCall> ToolCalls)
{
    public static ModelAnswer Say(string text) => new(text, []);

    public static ModelAnswer Call(string name, object arguments) =>
        new("", [new ModelToolCall("call_" + Guid.NewGuid().ToString("N")[..12], name, JsonSerializer.Serialize(arguments))]);
}

/// <summary>
/// An OpenAI-compatible model endpoint on a real loopback socket, answered by a test script. It serves
/// <c>GET {base}/models</c> and <c>POST {base}/chat/completions</c> (streamed as server-sent events, or as one
/// completion), which is all RedStar's Kilo provider uses. Every process of a test -- the orchestrator and each
/// sub-agent worker -- reaches it over TCP, so the provider, SDK and HTTP stack under test are the production ones.
/// </summary>
internal sealed class FakeModelServer : IAsyncDisposable
{
    public const string ModelId = "fake/scripted";

    private readonly WebApplication _app;
    private readonly List<ModelRequest> _requests = [];

    private FakeModelServer(WebApplication app, Uri baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    /// <summary>The OpenAI-style base URL (ends in <c>/api/v1</c>, like Kilo's).</summary>
    public Uri BaseUrl { get; }

    /// <summary>Every chat request so far, in arrival order.</summary>
    public IReadOnlyList<ModelRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return [.. _requests];
            }
        }
    }

    public static async Task<FakeModelServer> StartAsync(Func<ModelRequest, Task<ModelAnswer>> script)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        FakeModelServer? server = null;

        app.MapGet("/api/v1/models", () => Results.Text(
            $$"""{"data":[{"id":"{{ModelId}}","context_length":131072}]}""", "application/json"));
        app.MapPost("/api/v1/chat/completions", async (HttpContext http) =>
        {
            var body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted);
            var request = Parse(body!, http.RequestAborted);
            lock (server!._requests)
            {
                server._requests.Add(request);
            }

            ModelAnswer answer;
            try
            {
                answer = await script(request);
            }
            catch (OperationCanceledException) when (http.RequestAborted.IsCancellationRequested)
            {
                return; // the caller went away (a killed process, a cancelled turn)
            }

            if (body!["stream"]?.GetValue<bool>() == true)
            {
                await WriteStreamAsync(http, request.Model, answer);
            }
            else
            {
                http.Response.ContentType = "application/json";
                await http.Response.WriteAsync(Completion(request.Model, answer).ToJsonString(), http.RequestAborted);
            }
        });

        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server = new FakeModelServer(app, new Uri(address.TrimEnd('/') + "/api/v1"));
        return server;
    }

    /// <summary>The environment a RedStar process needs to use this server as its Kilo provider.</summary>
    public Dictionary<string, string?> ProviderEnvironment() => new()
    {
        ["TapeAgent__DefaultProvider"] = "Kilo",
        ["RedStar__Agents__Kilo__BaseUrl"] = BaseUrl.ToString(),
        ["RedStar__Agents__Kilo__ApiKey"] = "",
        ["RedStar__Agents__Kilo__DefaultModel"] = ModelId,
        ["RedStar__Agents__Kilo__OrganizationId"] = "",
        ["NO_PROXY"] = "127.0.0.1,localhost",
    };

    public async ValueTask DisposeAsync()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await _app.StopAsync(stop.Token);
        }
        catch (OperationCanceledException)
        {
        }

        await _app.DisposeAsync();
    }

    private static ModelRequest Parse(JsonNode body, CancellationToken aborted)
    {
        var messages = new List<ModelMessage>();
        foreach (var node in body["messages"]?.AsArray() ?? [])
        {
            var calls = (node!["tool_calls"]?.AsArray() ?? [])
                .Select(c => new ModelToolCall(
                    c!["id"]!.GetValue<string>(),
                    c["function"]!["name"]!.GetValue<string>(),
                    c["function"]!["arguments"]?.GetValue<string>() ?? "{}"))
                .ToList();
            messages.Add(new ModelMessage(node["role"]!.GetValue<string>(), TextOf(node["content"]), calls, node["tool_call_id"]?.GetValue<string>()));
        }

        var tools = (body["tools"]?.AsArray() ?? [])
            .Select(t => t!["function"]!)
            .Select(f => new ModelTool(
                f["name"]!.GetValue<string>(), f["description"]?.GetValue<string>() ?? "", f["parameters"]?.ToJsonString() ?? "{}"))
            .ToList();
        return new ModelRequest(body["model"]?.GetValue<string>() ?? "", messages, aborted) { Tools = tools };
    }

    /// <summary>A message's content: a string, or an array of text parts.</summary>
    private static string TextOf(JsonNode? content) => content switch
    {
        null => "",
        JsonValue v => v.GetValue<string>(),
        JsonArray parts => string.Concat(parts.Select(p => p?["text"]?.GetValue<string>() ?? "")),
        _ => content.ToJsonString(),
    };

    private static JsonObject Completion(string model, ModelAnswer answer)
    {
        var message = new JsonObject { ["role"] = "assistant", ["content"] = answer.ToolCalls.Count > 0 ? null : answer.Text };
        if (answer.ToolCalls.Count > 0)
        {
            message["tool_calls"] = ToolCallsJson(answer, withIndex: false);
        }

        return new JsonObject
        {
            ["id"] = "chatcmpl-fake",
            ["object"] = "chat.completion",
            ["created"] = 1,
            ["model"] = model,
            ["choices"] = new JsonArray(new JsonObject
            {
                ["index"] = 0,
                ["message"] = message,
                ["finish_reason"] = answer.ToolCalls.Count > 0 ? "tool_calls" : "stop",
            }),
            ["usage"] = new JsonObject { ["prompt_tokens"] = 1, ["completion_tokens"] = 1, ["total_tokens"] = 2 },
        };
    }

    private static async Task WriteStreamAsync(HttpContext http, string model, ModelAnswer answer)
    {
        http.Response.ContentType = "text/event-stream";
        var delta = new JsonObject { ["role"] = "assistant" };
        if (answer.ToolCalls.Count > 0)
        {
            delta["tool_calls"] = ToolCallsJson(answer, withIndex: true);
        }
        else
        {
            delta["content"] = answer.Text;
        }

        await WriteEventAsync(http, Chunk(model, delta, finishReason: null));
        await WriteEventAsync(http, Chunk(model, new JsonObject(), answer.ToolCalls.Count > 0 ? "tool_calls" : "stop"));
        await http.Response.WriteAsync("data: [DONE]\n\n", http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }

    private static JsonObject Chunk(string model, JsonObject delta, string? finishReason) => new()
    {
        ["id"] = "chatcmpl-fake",
        ["object"] = "chat.completion.chunk",
        ["created"] = 1,
        ["model"] = model,
        ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finishReason }),
    };

    private static JsonArray ToolCallsJson(ModelAnswer answer, bool withIndex) =>
        [.. answer.ToolCalls.Select((c, i) =>
        {
            var call = new JsonObject
            {
                ["id"] = c.Id,
                ["type"] = "function",
                ["function"] = new JsonObject { ["name"] = c.Name, ["arguments"] = c.Arguments },
            };
            if (withIndex)
            {
                call["index"] = i;
            }

            return (JsonNode)call;
        })];

    private static async Task WriteEventAsync(HttpContext http, JsonObject chunk)
    {
        await http.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n", Encoding.UTF8, http.RequestAborted);
        await http.Response.Body.FlushAsync(http.RequestAborted);
    }
}
