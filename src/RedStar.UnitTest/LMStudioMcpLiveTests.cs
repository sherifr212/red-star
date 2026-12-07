using Microsoft.Extensions.AI;

using RedStar.Base;
using RedStar.Base.Agents.LMStudio;

namespace RedStar.UnitTest;

/// <summary>
/// Opt-in tests against a real LM Studio server with <c>mcp.json</c> servers configured. mcp.json plugins
/// require an API token, so these cannot run anonymously. Enable with:
/// <c>REDSTAR_LMSTUDIO_LIVE_KEY</c> (required), <c>REDSTAR_LMSTUDIO_LIVE_URL</c> (default
/// <c>http://127.0.0.1:1234/v1</c>), <c>REDSTAR_LMSTUDIO_LIVE_MODEL</c> (a loaded tool-capable model, required).
/// Without the key/model they report as skipped.
/// </summary>
public class LMStudioMcpLiveTests
{
    private sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (string.IsNullOrEmpty(Key) || string.IsNullOrEmpty(Model))
            {
                Skip = "Set REDSTAR_LMSTUDIO_LIVE_KEY and REDSTAR_LMSTUDIO_LIVE_MODEL to run live LM Studio MCP tests.";
            }
        }
    }

    private static string? Key => Environment.GetEnvironmentVariable("REDSTAR_LMSTUDIO_LIVE_KEY");

    private static string? Model => Environment.GetEnvironmentVariable("REDSTAR_LMSTUDIO_LIVE_MODEL");

    private static string Url => Environment.GetEnvironmentVariable("REDSTAR_LMSTUDIO_LIVE_URL") ?? "http://127.0.0.1:1234/v1";

    private static RedStarOptions Options() => new()
    {
        Agents = new AgentsOptions { LMStudio = new LMStudioAgentOptions { BaseUrl = Url, ApiKey = Key!, DefaultModel = Model! } },
    };

    [LiveFact]
    public async Task McpJsonServers_AreAcceptedByServer_AndStreamCompletes()
    {
        var plugins = LMStudioAgentFactory.ResolveMcpPluginIds(Options(), new LMStudioMcpJsonPluginSource(), out _);
        Assert.NotEmpty(plugins);

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var client = new LMStudioNativeChatClient(http, LMStudioEndpoints.NativeChat(Url), Key, Model!, plugins);

        var updates = new List<ChatResponseUpdate>();
        await foreach (var u in client.GetStreamingResponseAsync(
            [new ChatMessage(ChatRole.User, "Reply with the single word: pong")], new ChatOptions { MaxOutputTokens = 200 }))
        {
            updates.Add(u);
        }

        Assert.NotNull(client.PreviousResponseId);
        Assert.Contains(updates, u => u.Contents.OfType<UsageContent>().Any());
    }

    [LiveFact]
    public async Task UnknownPlugin_IsRejectedWithPermissionError()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(1) };
        var client = new LMStudioNativeChatClient(http, LMStudioEndpoints.NativeChat(Url), Key, Model!, ["mcp/definitely-not-configured"]);

        var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync([new ChatMessage(ChatRole.User, "hi")]))
            {
            }
        });

        Assert.Contains("Permission denied to use plugin", ex.Message);
    }
}
